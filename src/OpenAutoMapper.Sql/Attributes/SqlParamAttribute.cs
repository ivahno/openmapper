#nullable enable

using System;

namespace OpenAutoMapper.Sql;

/// <summary>
/// Gives a method parameter its database type explicitly, as the database spells it
/// ("varchar(20)", "decimal(9,2)", "timestamptz"). Needed when the generator can't bind the
/// parameter to a column (CTEs, derived tables, function arguments); otherwise it overrides the
/// column's type. The provider translates the text at build time.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter, AllowMultiple = false)]
public sealed class SqlParamAttribute : Attribute
{
    public SqlParamAttribute(string storeType)
    {
        StoreType = storeType ?? throw new ArgumentNullException(nameof(storeType));
    }

    /// <summary>The database type name, with length/precision/scale where they apply.</summary>
    public string StoreType { get; }

    /// <summary>
    /// True when <see cref="StoreType"/> names a user-defined table type (a SQL Server
    /// table-valued parameter such as "dbo.IntList").
    /// </summary>
    public bool IsTableType { get; set; }
}
