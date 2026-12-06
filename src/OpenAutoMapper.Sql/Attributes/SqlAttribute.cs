#nullable enable

using System;

namespace OpenAutoMapper.Sql;

/// <summary>
/// Declares the SQL of a partial method. The generator parses the literal at build time, checks
/// parameters and result columns against the table metadata, and writes the method body.
/// The SQL must be a string literal (raw literals allowed).
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class SqlAttribute : Attribute
{
    public SqlAttribute(string sql)
    {
        Sql = sql ?? throw new ArgumentNullException(nameof(sql));
    }

    /// <summary>The SQL text.</summary>
    public string Sql { get; }
}
