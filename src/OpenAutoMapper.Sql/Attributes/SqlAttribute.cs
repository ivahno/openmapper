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

/// <summary>
/// Declares a reader for SQL built at runtime: a partial method taking the caller's command and a
/// <see cref="System.Threading.CancellationToken"/>, returning <c>Task&lt;T?&gt;</c>,
/// <c>Task&lt;IReadOnlyList&lt;T&gt;&gt;</c> or a scalar task. The generator writes the mapping into
/// <c>T</c> by member name; the columns are checked when the command runs
/// (<see cref="ShapeMismatchException"/> for a missing one). The command is disposed after reading.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class SqlReaderAttribute : Attribute
{
}
