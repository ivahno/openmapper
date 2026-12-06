#nullable enable

using System;
using System.Data;

namespace OpenAutoMapper.Sql;

// Table-keyed database metadata, written as C# by `oam sql scaffold` (ADR 0001 D3). The generator
// reads it at build time to type parameters and check result columns; it is never read at runtime.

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
    public SqlColumnAttribute(string schema, string table, string column, SqlDbType type)
    {
        Schema = schema ?? throw new ArgumentNullException(nameof(schema));
        Table = table ?? throw new ArgumentNullException(nameof(table));
        Column = column ?? throw new ArgumentNullException(nameof(column));
        Type = type;
    }

    public string Schema { get; }

    public string Table { get; }

    /// <summary>The column name as the database spells it (may contain spaces or dots).</summary>
    public string Column { get; }

    public SqlDbType Type { get; }

    /// <summary>Length for character and binary types (-1 for max).</summary>
    public int Size { get; set; }

    public byte Precision { get; set; }

    public byte Scale { get; set; }

    public bool IsNullable { get; set; }

    public bool IsKey { get; set; }

    public bool IsIdentity { get; set; }

    public bool IsRowVersion { get; set; }

    public bool IsComputed { get; set; }
}
