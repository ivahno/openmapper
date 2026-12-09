using System.Collections.Generic;
using OpenAutoMapper.OData;

namespace OpenAutoMapper.Sql.Postgres.IntegrationTests.Data;

/// <summary>A view model over shop.item (ADR 0004 D2): its notes are a navigation, filled from a child source.</summary>
public sealed record ItemView
{
    public long ItemId { get; init; }

    public string Sku { get; init; } = "";

    public string? Name { get; init; }

    public decimal Price { get; init; }

    public string[] Tags { get; init; } = [];

    public Grade Grade { get; init; }

    public List<NoteView> Notes { get; init; } = [];
}

[ODataEntity]
public sealed record NoteView(long ItemId, string Body);

/// <summary>Base queries OData composes around (ADR 0004 D3): described by oam sql prepare, never run by themselves.</summary>
public static partial class Sources
{
    // minPrice twice, an enum and an array.
    [Sql("""
        select i.item_id, i.sku, i.name, i.price, i.tags, i.grade
        from shop.item i
        where i.price >= @minPrice and i.price < @minPrice * 100 and (i.grade >= @grade or i.sku = any(@skus))
        """)]
    public static partial SqlSource<ItemView> Items(this PostgresSession session, decimal minPrice, Grade grade, string[] skus);

    // A CTE stays inside the derived table on PostgreSQL.
    [Sql("""
        with kept as (select n.item_id, n.body from shop.note n where n.body <> @skip)
        select k.item_id, k.body from kept k -- notes but one
        """)]
    public static partial SqlSource<NoteView> Notes(this PostgresSession session, string skip);
}
