#nullable enable

using System;

namespace OpenAutoMapper.Sql;

/// <summary>
/// Excludes a member of a result type from SQL mapping. Every other settable member must be bound
/// to a result column (strict by default).
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter, AllowMultiple = false)]
public sealed class SqlIgnoreAttribute : Attribute
{
}

/// <summary>
/// Registry entry the generator writes for every [Sql] method, as constant data, so tests
/// (OpenAutoMapper.Sql.Testing) and tools (<c>oam sql verify</c>) can check each query against a
/// database without running user code. Not meant to be written by hand.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class SqlQueryAttribute : Attribute
{
    public SqlQueryAttribute(string name, string sql, string parameters, string columns)
    {
        Name = name;
        Sql = sql;
        Parameters = parameters;
        Columns = columns;
    }

    /// <summary>Containing type and method, e.g. "Catalog.ItemQueries.FindBySkuAsync".</summary>
    public string Name { get; }

    /// <summary>The SQL text.</summary>
    public string Sql { get; }

    /// <summary>Parameters as "@name storeType" separated by ";" ("@ids table dbo.IntList" for table types).</summary>
    public string Parameters { get; }

    /// <summary>Expected result columns as "name storeType?" separated by ";" (type empty when unknown at build time).</summary>
    public string Columns { get; }
}
