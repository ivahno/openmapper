using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using NpgsqlTypes;
using OpenAutoMapper.Sql.Postgres;

namespace OpenAutoMapper.Benchmarks.Sql.Postgres;

/// <summary>
/// The same operations four ways: hand-written ADO.NET (baseline), OpenAutoMapper.Sql, EF Core with AsNoTracking,
/// and EF Core with compiled queries. Every contender opens its connection from the same NpgsqlDataSource pool per
/// operation (EF through a pooled context factory over it); writes run in a transaction that is rolled back.
/// </summary>
[MemoryDiagnoser]
[CategoriesColumn]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
public class PostgresBenchmarks
{
    private const string ItemColumns = "item_id, sku, name, price, quantity, created_at, shipped_on, is_active";

    private static readonly Func<BenchContext, long, Task<ItemEntity?>> _compiledById =
        EF.CompileAsyncQuery((BenchContext c, long id) => c.Items.AsNoTracking().FirstOrDefault(i => i.ItemId == id));

    private static readonly Func<BenchContext, int, IAsyncEnumerable<ItemEntity>> _compiledPage =
        EF.CompileAsyncQuery((BenchContext c, int offset) => c.Items.AsNoTracking().OrderBy(i => i.ItemId).Skip(offset).Take(100));

    private static readonly long[] _ids = [7, 99, 512, 1024, 2048, 3001, 4096, 5555, 7777, 9999];

    private NpgsqlDataSource _dataSource = null!;
    private PooledDbContextFactory<BenchContext> _contexts = null!;
    private long _id;

    [GlobalSetup]
    public void Setup()
    {
        var connectionString = Environment.GetEnvironmentVariable("OAM_BENCH_PG")
            ?? throw new InvalidOperationException("Set OAM_BENCH_PG to the benchmark database (eng/sql-benchmarks.sh does).");
        _dataSource = NpgsqlDataSource.Create(connectionString);
        _contexts = new PooledDbContextFactory<BenchContext>(new DbContextOptionsBuilder<BenchContext>().UseNpgsql(_dataSource).Options);
    }

    [GlobalCleanup]
    public void Cleanup() => _dataSource.Dispose();

    // A different row each call, the same sequence for every contender.
    private long NextId() => _id = (_id % 9_990) + 1;

    // Every page call skips the same rows: a moving offset made each call's cost depend on where the shared counter was.
    private const int PageOffset = 4_000;

    // ---- by key

    [Benchmark(Baseline = true), BenchmarkCategory("ById")]
    public async Task<ItemRow?> ById_Ado()
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"select {ItemColumns} from bench.item where item_id = @id", connection);
        command.Parameters.Add(new NpgsqlParameter<long>("id", NpgsqlDbType.Bigint) { TypedValue = NextId() });
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Read(reader) : null;
    }

    [Benchmark, BenchmarkCategory("ById")]
    public async Task<ItemRow?> ById_OpenAutoMapper()
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        return await new PostgresSession(connection).ByIdAsync(NextId(), default);
    }

    [Benchmark, BenchmarkCategory("ById")]
    public async Task<ItemEntity?> ById_EfCore()
    {
        await using var context = _contexts.CreateDbContext();
        var id = NextId();
        return await context.Items.AsNoTracking().FirstOrDefaultAsync(i => i.ItemId == id);
    }

    [Benchmark, BenchmarkCategory("ById")]
    public async Task<ItemEntity?> ById_EfCoreCompiled()
    {
        await using var context = _contexts.CreateDbContext();
        return await _compiledById(context, NextId());
    }

    // ADR 0003 D4: the same lookup with positional parameters ($1, unnamed): Npgsql then sends the SQL as written,
    // without rewriting @names. Compared with ById_Ado, it shows what the rewriting costs.
    [Benchmark, BenchmarkCategory("ById")]
    public async Task<ItemRow?> ById_AdoPositional()
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"select {ItemColumns} from bench.item where item_id = $1", connection);
        command.Parameters.Add(new NpgsqlParameter<long> { NpgsqlDbType = NpgsqlDbType.Bigint, TypedValue = NextId() });
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Read(reader) : null;
    }

    // ---- a page of 100

    [Benchmark(Baseline = true), BenchmarkCategory("Page100")]
    public async Task<List<ItemRow>> Page_Ado()
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"select {ItemColumns} from bench.item order by item_id limit 100 offset @offset", connection);
        command.Parameters.Add(new NpgsqlParameter<int>("offset", NpgsqlDbType.Integer) { TypedValue = PageOffset });
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<ItemRow>();
        while (await reader.ReadAsync())
        {
            rows.Add(Read(reader));
        }

        return rows;
    }

    [Benchmark, BenchmarkCategory("Page100")]
    public async Task<IReadOnlyList<ItemRow>> Page_OpenAutoMapper()
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        return await new PostgresSession(connection).PageAsync(PageOffset, default);
    }

    [Benchmark, BenchmarkCategory("Page100")]
    public async Task<List<ItemEntity>> Page_EfCore()
    {
        await using var context = _contexts.CreateDbContext();
        var offset = PageOffset; // a variable, so EF Core sends a parameter as the others do (a constant would be inlined)
        return await context.Items.AsNoTracking().OrderBy(i => i.ItemId).Skip(offset).Take(100).ToListAsync();
    }

    [Benchmark, BenchmarkCategory("Page100")]
    public async Task<List<ItemEntity>> Page_EfCoreCompiled()
    {
        await using var context = _contexts.CreateDbContext();
        var rows = new List<ItemEntity>();
        await foreach (var item in _compiledPage(context, PageOffset))
        {
            rows.Add(item);
        }

        return rows;
    }

    // ---- ten keys: = any(@ids)

    [Benchmark(Baseline = true), BenchmarkCategory("ByIds10")]
    public async Task<List<ItemRow>> ByIds_Ado()
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"select {ItemColumns} from bench.item where item_id = any(@ids)", connection);
        command.Parameters.Add(new NpgsqlParameter<long[]>("ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { TypedValue = _ids });
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<ItemRow>();
        while (await reader.ReadAsync())
        {
            rows.Add(Read(reader));
        }

        return rows;
    }

    [Benchmark, BenchmarkCategory("ByIds10")]
    public async Task<IReadOnlyList<ItemRow>> ByIds_OpenAutoMapper()
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        return await new PostgresSession(connection).ByIdsAsync(_ids, default);
    }

    [Benchmark, BenchmarkCategory("ByIds10")]
    public async Task<List<ItemEntity>> ByIds_EfCore()
    {
        await using var context = _contexts.CreateDbContext();
        return await context.Items.AsNoTracking().Where(i => _ids.Contains(i.ItemId)).ToListAsync();
    }

    // ---- a join, projected

    [Benchmark(Baseline = true), BenchmarkCategory("JoinProjection")]
    public async Task<List<ItemNote>> Join_Ado()
    {
        var from = NextId() % 9_900 + 1;
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("select i.sku, n.body, n.created_at from bench.note n join bench.item i on i.item_id = n.item_id where n.item_id between @from and @to", connection);
        command.Parameters.Add(new NpgsqlParameter<long>("from", NpgsqlDbType.Bigint) { TypedValue = from });
        command.Parameters.Add(new NpgsqlParameter<long>("to", NpgsqlDbType.Bigint) { TypedValue = from + 9 });
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<ItemNote>();
        while (await reader.ReadAsync())
        {
            rows.Add(new ItemNote(reader.GetString(0), reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2)));
        }

        return rows;
    }

    [Benchmark, BenchmarkCategory("JoinProjection")]
    public async Task<IReadOnlyList<ItemNote>> Join_OpenAutoMapper()
    {
        var from = NextId() % 9_900 + 1;
        await using var connection = await _dataSource.OpenConnectionAsync();
        return await new PostgresSession(connection).NotesAsync(from, from + 9, default);
    }

    [Benchmark, BenchmarkCategory("JoinProjection")]
    public async Task<List<ItemNote>> Join_EfCore()
    {
        var from = NextId() % 9_900 + 1;
        var to = from + 9;
        await using var context = _contexts.CreateDbContext();
        return await context.Notes.AsNoTracking()
            .Where(n => n.ItemId >= from && n.ItemId <= to)
            .Select(n => new ItemNote(n.Item.Sku, n.Body, n.CreatedAt))
            .ToListAsync();
    }

    // ---- a scalar

    [Benchmark(Baseline = true), BenchmarkCategory("Count")]
    public async Task<int> Count_Ado()
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("select count(*)::int from bench.item where price > @min", connection);
        command.Parameters.Add(new NpgsqlParameter<decimal>("min", NpgsqlDbType.Numeric) { TypedValue = 50m });
        return (int)(await command.ExecuteScalarAsync())!;
    }

    [Benchmark, BenchmarkCategory("Count")]
    public async Task<int> Count_OpenAutoMapper()
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        return await new PostgresSession(connection).CountAsync(50m, default);
    }

    [Benchmark, BenchmarkCategory("Count")]
    public async Task<int> Count_EfCore()
    {
        await using var context = _contexts.CreateDbContext();
        return await context.Items.CountAsync(i => i.Price > 50m);
    }

    // ---- an insert (rolled back)

    [Benchmark(Baseline = true), BenchmarkCategory("Insert")]
    public async Task<long> Insert_Ado()
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand("insert into bench.item (sku, name, price, quantity, created_at, is_active) values (@sku, @name, @price, @quantity, @createdAt, true) returning item_id", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter<string>("sku", NpgsqlDbType.Text) { TypedValue = "NEW-" + NextId() });
        command.Parameters.Add(new NpgsqlParameter<string?>("name", NpgsqlDbType.Text) { TypedValue = "New item" });
        command.Parameters.Add(new NpgsqlParameter<decimal>("price", NpgsqlDbType.Numeric) { TypedValue = 9.99m });
        command.Parameters.Add(new NpgsqlParameter<int>("quantity", NpgsqlDbType.Integer) { TypedValue = 3 });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>("createdAt", NpgsqlDbType.TimestampTz) { TypedValue = DateTimeOffset.UnixEpoch });
        var id = (long)(await command.ExecuteScalarAsync())!;
        await transaction.RollbackAsync();
        return id;
    }

    [Benchmark, BenchmarkCategory("Insert")]
    public async Task<long> Insert_OpenAutoMapper()
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var id = await new PostgresSession(connection, transaction).InsertAsync("NEW-" + NextId(), "New item", 9.99m, 3, DateTimeOffset.UnixEpoch, default);
        await transaction.RollbackAsync();
        return id;
    }

    [Benchmark, BenchmarkCategory("Insert")]
    public async Task<long> Insert_EfCore()
    {
        await using var context = _contexts.CreateDbContext();
        await using var transaction = await context.Database.BeginTransactionAsync();
        var item = new ItemEntity { Sku = "NEW-" + NextId(), Name = "New item", Price = 9.99m, Quantity = 3, CreatedAt = DateTimeOffset.UnixEpoch, IsActive = true };
        context.Items.Add(item);
        // Inside the caller's transaction EF Core would wrap SaveChanges in a savepoint (an extra round trip to release
        // it) that the other contenders don't pay; a lone SaveChanges outside a transaction wouldn't have it either.
        context.Database.AutoSavepointsEnabled = false;
        await context.SaveChangesAsync();
        await transaction.RollbackAsync();
        return item.ItemId;
    }

    // ---- compare-and-set on xmin (rolled back)

    [Benchmark(Baseline = true), BenchmarkCategory("UpdateCas")]
    public async Task<uint?> Update_Ado()
    {
        var id = NextId();
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        uint version;
        await using (var read = new NpgsqlCommand("select xmin from bench.item where item_id = @id", connection, transaction))
        {
            read.Parameters.Add(new NpgsqlParameter<long>("id", NpgsqlDbType.Bigint) { TypedValue = id });
            version = (uint)(await read.ExecuteScalarAsync())!;
        }

        await using var command = new NpgsqlCommand("update bench.item set price = @price where item_id = @id and xmin = @version returning xmin", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter<decimal>("price", NpgsqlDbType.Numeric) { TypedValue = 1.25m });
        command.Parameters.Add(new NpgsqlParameter<long>("id", NpgsqlDbType.Bigint) { TypedValue = id });
        command.Parameters.Add(new NpgsqlParameter<uint>("version", NpgsqlDbType.Xid) { TypedValue = version });
        var result = (uint?)await command.ExecuteScalarAsync();
        await transaction.RollbackAsync();
        return result;
    }

    [Benchmark, BenchmarkCategory("UpdateCas")]
    public async Task<uint?> Update_OpenAutoMapper()
    {
        var id = NextId();
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var session = new PostgresSession(connection, transaction);
        var version = await session.VersionAsync(id, default);
        var result = await session.SetPriceAsync(1.25m, id, version, default);
        await transaction.RollbackAsync();
        return result;
    }

    [Benchmark, BenchmarkCategory("UpdateCas")]
    public async Task<int> Update_EfCore()
    {
        // The single-statement form EF Core has: ExecuteUpdate on key and xmin (it returns the row count, not the new xmin).
        var id = NextId();
        await using var context = _contexts.CreateDbContext();
        await using var transaction = await context.Database.BeginTransactionAsync();
        var version = await context.Items.Where(i => i.ItemId == id).Select(i => i.Version).FirstAsync();
        var changed = await context.Items.Where(i => i.ItemId == id && i.Version == version).ExecuteUpdateAsync(s => s.SetProperty(i => i.Price, 1.25m));
        await transaction.RollbackAsync();
        return changed;
    }

    private static ItemRow Read(NpgsqlDataReader reader) =>
        new(reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetDecimal(3), reader.GetInt32(4),
            reader.GetFieldValue<DateTimeOffset>(5), reader.IsDBNull(6) ? null : reader.GetFieldValue<DateOnly>(6), reader.GetBoolean(7));
}
