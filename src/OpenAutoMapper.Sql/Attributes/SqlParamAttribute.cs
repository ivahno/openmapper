#nullable enable

using System;
using System.Data;

namespace OpenAutoMapper.Sql;

/// <summary>
/// Gives a method parameter its SQL type explicitly. Needed when the generator can't bind the
/// parameter to a column (CTEs, derived tables, function arguments); otherwise it overrides the
/// column's type.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter, AllowMultiple = false)]
public sealed class SqlParamAttribute : Attribute
{
    public SqlParamAttribute(SqlDbType type)
    {
        Type = type;
    }

    /// <summary>The SQL type.</summary>
    public SqlDbType Type { get; }

    /// <summary>Length for character and binary types (-1 for max).</summary>
    public int Size { get; set; }

    /// <summary>Precision for decimal.</summary>
    public byte Precision { get; set; }

    /// <summary>Scale for decimal, datetime2, datetimeoffset and time.</summary>
    public byte Scale { get; set; }

    /// <summary>User-defined table type name for table-valued parameters (e.g. "dbo.IntList").</summary>
    public string? TypeName { get; set; }
}
