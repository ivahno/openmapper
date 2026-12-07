using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

using OpenAutoMapper.Sql.Generators;

namespace OpenAutoMapper.Sql.SqlServer.Generator;

internal sealed record ColumnModel(string Schema, string Table, string Column, string StoreType, bool IsNullable);

internal sealed record MetadataModel(string DefaultSchema, EquatableArray<ColumnModel> Columns)
{
    public static readonly MetadataModel Empty = new("dbo", EquatableArray<ColumnModel>.Empty);

    private Dictionary<(string Schema, string Table), Dictionary<string, ColumnModel>>? _index;

    public bool TableExists(string schema, string table) =>
        GetIndex().ContainsKey((schema, table));

    public bool TryGetColumn(string? schema, string? table, string columnName, out ColumnModel? column)
    {
        if (schema is not null && table is not null
            && GetIndex().TryGetValue((schema, table), out var columns)
            && columns.TryGetValue(columnName, out column))
        {
            return true;
        }

        column = null;
        return false;
    }

    public bool Equals(MetadataModel? other) =>
        other is not null && string.Equals(DefaultSchema, other.DefaultSchema, StringComparison.Ordinal) && Columns.Equals(other.Columns);

    public override int GetHashCode() => (DefaultSchema.GetHashCode() * 397) ^ Columns.GetHashCode();

    private Dictionary<(string Schema, string Table), Dictionary<string, ColumnModel>> GetIndex()
    {
        var existing = System.Threading.Volatile.Read(ref _index);
        if (existing is not null)
        {
            return existing;
        }

        var built = new Dictionary<(string Schema, string Table), Dictionary<string, ColumnModel>>(TableKeyComparer.Instance);
        foreach (var c in Columns.Items)
        {
            var key = (c.Schema, c.Table);
            if (!built.TryGetValue(key, out var tableColumns))
            {
                tableColumns = new Dictionary<string, ColumnModel>(StringComparer.OrdinalIgnoreCase);
                built[key] = tableColumns;
            }

            if (!tableColumns.ContainsKey(c.Column))
            {
                tableColumns[c.Column] = c;
            }
        }

        return System.Threading.Interlocked.CompareExchange(ref _index, built, null) ?? built;
    }

    private sealed class TableKeyComparer : IEqualityComparer<(string Schema, string Table)>
    {
        public static readonly TableKeyComparer Instance = new();

        public bool Equals((string Schema, string Table) x, (string Schema, string Table) y) =>
            string.Equals(x.Schema, y.Schema, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Table, y.Table, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Schema, string Table) obj) =>
            (StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Schema) * 397)
            ^ StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Table);
    }
}

internal sealed record BoundSqlIndex(EquatableArray<BoundSql> Items)
{
    private Dictionary<string, BoundSql>? _bySql;

    public BoundSql Find(string sql)
    {
        var map = GetMap();
        return map.TryGetValue(sql, out var bound) ? bound : BoundSql.Failed(sql, "no bind result");
    }

    public bool Equals(BoundSqlIndex? other) => other is not null && Items.Equals(other.Items);

    public override int GetHashCode() => Items.GetHashCode();

    private Dictionary<string, BoundSql> GetMap()
    {
        var existing = System.Threading.Volatile.Read(ref _bySql);
        if (existing is not null)
        {
            return existing;
        }

        var built = new Dictionary<string, BoundSql>(Items.Count, StringComparer.Ordinal);
        foreach (var item in Items.Items)
        {
            if (!built.ContainsKey(item.Sql))
            {
                built[item.Sql] = item;
            }
        }

        return System.Threading.Interlocked.CompareExchange(ref _bySql, built, null) ?? built;
    }
}
