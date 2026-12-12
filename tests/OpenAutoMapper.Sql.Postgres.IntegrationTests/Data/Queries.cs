using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;

namespace OpenAutoMapper.Sql.Postgres.IntegrationTests.Data;

public enum Grade : short
{
    None = 0,
    Good = 1,
    Best = 2,
}

/// <summary>A row of shop.item; snake_case columns map to these members by name, ignoring underscores.</summary>
public sealed record Item(long ItemId, string Sku, string? Name, decimal Price, string[] Tags, string? Attrs, Grade Grade, DateTimeOffset CreatedAt, DateOnly? ShippedOn, Guid? ExternalId, byte[]? Photo);

public sealed record ItemNote(string Sku, string Body);

public sealed record ItemNoteOrNone(string Sku, string? Body);

public sealed record Summary(long ItemId, string Sku, long Notes);

public sealed record Versioned(long ItemId, uint Version);

public sealed class IdSku
{
    public long ItemId { get; set; }

    public string Sku { get; set; } = "";
}

/// <summary>shop.item as EF Core (Npgsql) scaffolds it; its navigations bind to no column (1.3.2 S3, per type).</summary>
[SqlResult(Navigations = SqlNavigationHandling.Ignore)]
public partial class ItemEntity
{
    public long ItemId { get; set; }

    public string Sku { get; set; } = null!;

    public string? Name { get; set; }

    public decimal Price { get; set; }

    public virtual ICollection<NoteEntity> Notes { get; set; } = new List<NoteEntity>();
}

[SqlResult(Navigations = SqlNavigationHandling.Ignore)]
public partial class NoteEntity
{
    public Guid NoteId { get; set; }

    public long ItemId { get; set; }

    public string Body { get; set; } = null!;

    public virtual ItemEntity Item { get; set; } = null!;
}

public static partial class Queries
{
    [Sql("select item_id, sku, name, price from shop.item where sku = @sku")]
    public static partial Task<ItemEntity?> ItemEntityBySkuAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);

    [Sql("select note_id, item_id, body from shop.note where item_id = @itemId order by body")]
    public static partial Task<IReadOnlyList<NoteEntity>> NoteEntitiesAsync(this ISqlSession session, long itemId, CancellationToken cancellationToken);

    [Sql("select item_id, sku, name, price, tags, attrs::text as attrs, grade, created_at, shipped_on, external_id, photo from shop.item where sku = @sku")]
    public static partial Task<Item?> ItemBySkuAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);

    [Sql("select item_id, sku, name, price, tags, attrs::text as attrs, grade, created_at, shipped_on, external_id, photo from shop.item where item_id = any(@ids) order by item_id")]
    public static partial Task<IReadOnlyList<Item>> ItemsByIdsAsync(this ISqlSession session, long[] ids, CancellationToken cancellationToken);

    [Sql("select count(*) from shop.item where tags @> @tags")]
    public static partial Task<long> CountTaggedAsync(this ISqlSession session, List<string> tags, CancellationToken cancellationToken);

    [Sql("""
        insert into shop.item (sku, name, price, tags, attrs, grade, shipped_on, external_id)
        values (@sku, @name, @price, @tags, @attrs, @grade, @shippedOn, @externalId)
        returning item_id
        """)]
    public static partial Task<long> InsertAsync(this ISqlSession session, string sku, string? name, decimal price, string[] tags,
        [SqlParam("jsonb")] string? attrs, Grade grade, DateOnly? shippedOn, Guid? externalId, CancellationToken cancellationToken);

    [Sql("""
        insert into shop.item (sku, price) values (@sku, @price)
        on conflict (sku) do update set price = excluded.price
        returning item_id, xmin as version
        """)]
    public static partial Task<Versioned?> UpsertAsync(this ISqlSession session, string sku, decimal price, CancellationToken cancellationToken);

    [Sql("select item_id, xmin as version from shop.item where sku = @sku")]
    public static partial Task<Versioned?> VersionAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);

    // Compare-and-set on xmin: null when the row changed since its version was read.
    [Sql("update shop.item set price = @price where item_id = @id and xmin = @version returning xmin")]
    public static partial Task<uint?> SetPriceAsync(this ISqlSession session, decimal price, long id, uint version, CancellationToken cancellationToken);

    [Sql("update shop.item set created_at = @at where sku = @sku")]
    public static partial Task<int> TouchAsync(this ISqlSession session, string sku, DateTimeOffset at, CancellationToken cancellationToken);

    [Sql("select created_at from shop.item where sku = @sku")]
    public static partial Task<DateTimeOffset?> CreatedAtAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);

    [Sql("delete from shop.item where sku like @prefix || '%'")]
    public static partial Task<int> DeleteLikeAsync(this ISqlSession session, string prefix, CancellationToken cancellationToken);

    [Sql("with gone as (delete from shop.note where item_id = @id returning 1) select count(*)::int from gone")]
    public static partial Task<int> DeleteNotesAsync(this ISqlSession session, long id, CancellationToken cancellationToken);

    // An inner join: body is NOT NULL, so it maps to a non-nullable member without a check.
    [Sql("select i.sku, n.body from shop.item i join shop.note n on n.item_id = i.item_id order by i.sku, n.body")]
    public static partial Task<IReadOnlyList<ItemNote>> NotesAsync(this ISqlSession session, CancellationToken cancellationToken);

    // A left join: body can be NULL although the column is NOT NULL; a non-nullable member is checked when read.
    [Sql("select i.sku, n.body from shop.item i left join shop.note n on n.item_id = i.item_id order by i.sku, n.body")]
    public static partial Task<IReadOnlyList<ItemNote>> NotesOrNoneStrictAsync(this ISqlSession session, CancellationToken cancellationToken);

    [Sql("select i.sku, n.body from shop.item i left join shop.note n on n.item_id = i.item_id order by i.sku, n.body")]
    public static partial Task<IReadOnlyList<ItemNoteOrNone>> NotesOrNoneAsync(this ISqlSession session, CancellationToken cancellationToken);

    [Sql("select item_id, sku, notes from shop.item_summary order by item_id")]
    public static partial Task<IReadOnlyList<Summary>> SummariesAsync(this ISqlSession session, CancellationToken cancellationToken);

    // Lists of scalars: each element read as a member is (NOT NULL read as it is, NULL only into a nullable element).
    [Sql("select sku from shop.item order by sku")]
    public static partial Task<IReadOnlyList<string>> SkusAsync(this ISqlSession session, CancellationToken cancellationToken);

    [Sql("select name from shop.item order by item_id")]
    public static partial Task<IReadOnlyList<string?>> NamesAsync(this ISqlSession session, CancellationToken cancellationToken);

    [Sql("select upper(name) from shop.item order by item_id")]
    public static partial Task<IReadOnlyList<string>> UpperNamesStrictAsync(this ISqlSession session, CancellationToken cancellationToken);

    [Sql("select attrs ->> 'color' from shop.item where sku = @sku")]
    public static partial Task<string?> ColorAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);

    // Two statements in one batch: the first changes rows, the second returns the one result.
    [Sql("update shop.item set name = @name where sku = @sku; select name from shop.item where sku = @sku")]
    public static partial Task<string?> RenameAsync(this ISqlSession session, string name, string sku, CancellationToken cancellationToken);

    [Sql("select pg_advisory_xact_lock(hashtextextended(@key, 0))")]
    public static partial Task LockAsync(this ISqlSession session, string key, CancellationToken cancellationToken);

    // SQL built at runtime: the columns are checked by name when it runs.
    [SqlReader]
    public static partial Task<IReadOnlyList<IdSku>> ReadIdSkusAsync(DbCommand command, CancellationToken cancellationToken);
}
