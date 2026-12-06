#nullable enable

using System;

namespace OpenAutoMapper.Sql;

// Table-keyed database metadata, written as C# by `oam sql scaffold` (ADR 0001 D3). The generator
// reads it at build time to type parameters and check result columns; it is never read at runtime.
// Types are the database's own names ("varchar(20)", "datetime2(7)", "timestamptz"), so the same
// attributes serve every provider (ADR 0002).

/// <summary>Marks an assembly that carries SQL metadata, so referencing projects can find it cheaply.</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
public sealed class SqlMetadataAttribute : Attribute
{
}

/// <summary>Schema used for unqualified table names in [Sql] statements (default "dbo").</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
public sealed class SqlDefaultSchemaAttribute : Attribute
{
    public SqlDefaultSchemaAttribute(string schema)
    {
        Schema = schema ?? throw new ArgumentNullException(nameof(schema));
    }

    public string Schema { get; }
}

/// <summary>Declares a table or view.</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class SqlTableAttribute : Attribute
{
    public SqlTableAttribute(string schema, string name)
    {
        Schema = schema ?? throw new ArgumentNullException(nameof(schema));
        Name = name ?? throw new ArgumentNullException(nameof(name));
    }

    public string Schema { get; }

    public string Name { get; }

    /// <summary>True for a view.</summary>
    public bool IsView { get; set; }
}

/// <summary>Declares one column of a table or view; every column of a declared table is listed.</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class SqlColumnAttribute : Attribute
{
    public SqlColumnAttribute(string schema, string table, string column, string storeType)
    {
        Schema = schema ?? throw new ArgumentNullException(nameof(schema));
        Table = table ?? throw new ArgumentNullException(nameof(table));
        Column = column ?? throw new ArgumentNullException(nameof(column));
        StoreType = storeType ?? throw new ArgumentNullException(nameof(storeType));
    }

    public string Schema { get; }

    public string Table { get; }

    /// <summary>The column name as the database spells it (may contain spaces or dots).</summary>
    public string Column { get; }

    /// <summary>The database type name with length/precision/scale, e.g. "varchar(20)" or "decimal(9,2)".</summary>
    public string StoreType { get; }

    public bool IsNullable { get; set; }

    public bool IsKey { get; set; }

    public bool IsIdentity { get; set; }

    public bool IsRowVersion { get; set; }

    public bool IsComputed { get; set; }
}
