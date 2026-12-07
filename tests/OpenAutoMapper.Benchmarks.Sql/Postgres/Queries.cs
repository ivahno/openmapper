using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Postgres;

namespace OpenAutoMapper.Benchmarks.Sql.Postgres;

/// <summary>The operations as OpenAutoMapper.Sql methods (described: SqlDescriptions.cs, written by oam sql prepare).</summary>
public static partial class Queries
{
    [Sql("select item_id, sku, name, price, quantity, created_at, shipped_on, is_active from bench.item where item_id = @id")]
    public static partial Task<ItemRow?> ByIdAsync(this ISqlSession session, long id, CancellationToken cancellationToken);

    [Sql("select item_id, sku, name, price, quantity, created_at, shipped_on, is_active from bench.item order by item_id limit 100 offset @offset")]
    public static partial Task<IReadOnlyList<ItemRow>> PageAsync(this ISqlSession session, int offset, CancellationToken cancellationToken);

    [Sql("select item_id, sku, name, price, quantity, created_at, shipped_on, is_active from bench.item where item_id = any(@ids)")]
    public static partial Task<IReadOnlyList<ItemRow>> ByIdsAsync(this ISqlSession session, long[] ids, CancellationToken cancellationToken);

    [Sql("select i.sku, n.body, n.created_at from bench.note n join bench.item i on i.item_id = n.item_id where n.item_id between @from and @to")]
    public static partial Task<IReadOnlyList<ItemNote>> NotesAsync(this ISqlSession session, long from, long to, CancellationToken cancellationToken);

    [Sql("select count(*)::int from bench.item where price > @min")]
    public static partial Task<int> CountAsync(this ISqlSession session, decimal min, CancellationToken cancellationToken);

    [Sql("insert into bench.item (sku, name, price, quantity, created_at, is_active) values (@sku, @name, @price, @quantity, @createdAt, true) returning item_id")]
    public static partial Task<long> InsertAsync(this ISqlSession session, string sku, string? name, decimal price, int quantity, DateTimeOffset createdAt, CancellationToken cancellationToken);

    [Sql("select xmin from bench.item where item_id = @id")]
    public static partial Task<uint> VersionAsync(this ISqlSession session, long id, CancellationToken cancellationToken);

    [Sql("update bench.item set price = @price where item_id = @id and xmin = @version returning xmin")]
    public static partial Task<uint?> SetPriceAsync(this ISqlSession session, decimal price, long id, uint version, CancellationToken cancellationToken);
}
