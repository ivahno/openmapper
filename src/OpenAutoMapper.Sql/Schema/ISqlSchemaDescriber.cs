#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OpenAutoMapper.Sql.Schema;

/// <summary>A result column as the database describes it.</summary>
public sealed record DescribedColumn(int Ordinal, string Name, string StoreType, bool IsNullable)
{
    /// <summary>
    /// False when the database can't tell whether the column can be NULL (PostgreSQL: expressions, views, outer joins);
    /// <see cref="IsNullable"/> is then true. Generated readers check such columns when they read a NULL.
    /// </summary>
    public bool NullabilityKnown { get; init; } = true;
}

/// <summary>A parameter type the database infers from how the SQL uses it.</summary>
public sealed record DescribedParameter(string Name, string StoreType);

/// <summary>
/// The database's description of a query: its first result set, and the parameter types it infers
/// (<see cref="Parameters"/> is null when it can't infer them; <see cref="ParameterNote"/> says why).
/// </summary>
public sealed record QueryDescription(
    IReadOnlyList<DescribedColumn> Columns,
    IReadOnlyList<DescribedParameter>? Parameters,
    string? ParameterNote);

/// <summary>Why a query could not be described.</summary>
public enum DescribeFailure
{
    /// <summary>The SQL no longer compiles against the database (a dropped table or column, a renamed object).</summary>
    CompileError,

    /// <summary>The database can't describe it without running it (temp tables, branches of different shapes, dynamic SQL).</summary>
    NotDescribable,

    /// <summary>The login may not run the statement, and describing it needs the same permissions.</summary>
    PermissionDenied,
}

/// <summary>A query the database could not describe.</summary>
public sealed class SqlDescribeException : Exception
{
    public SqlDescribeException(DescribeFailure failure, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
    }

    public SqlDescribeException()
    {
    }

    public SqlDescribeException(string message)
        : base(message)
    {
    }

    public SqlDescribeException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public DescribeFailure Failure { get; }
}

/// <summary>
/// The provider-specific half of a schema check (OpenAutoMapper.Sql.Testing, <c>oam sql verify</c>): asks the
/// database to describe registered queries, and knows the provider's type system. SQL Server:
/// <c>SqlServerSchemaDescriber</c> in OpenAutoMapper.Sql.SqlServer.
/// </summary>
public interface ISqlSchemaDescriber
{
    /// <summary>Describes the query without running it; throws <see cref="SqlDescribeException"/> when it can't.</summary>
    Task<QueryDescription> DescribeAsync(RegisteredQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// The columns of a table or view as the database has them (in the same type spelling as
    /// <see cref="DescribeAsync"/>), or null when it doesn't exist. Compared with the [SqlColumn] metadata the
    /// code was built with: parameter types and OUTPUT table variables derive from it, so this covers what
    /// describing a query can't see.
    /// </summary>
    Task<IReadOnlyList<DescribedColumn>?> DescribeTableAsync(string schema, string table, CancellationToken cancellationToken);

    /// <summary>Whether the database carries the fixture marker, which allows running queries to learn their shape.</summary>
    Task<bool> IsFixtureAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Runs the query with NULL parameters inside a transaction that is rolled back, and returns the first result
    /// set's columns. Callers must check <see cref="IsFixtureAsync"/> first; implementations refuse otherwise.
    /// </summary>
    Task<IReadOnlyList<DescribedColumn>> ExecuteForShapeAsync(RegisteredQuery query, CancellationToken cancellationToken);

    /// <summary>Whether a column of <paramref name="storeType"/> can be read into <paramref name="kind"/> ("Int32", "String", ...).</summary>
    bool Fits(string storeType, string kind);

    /// <summary>Whether two type names denote the same column type ("rowversion" and "timestamp", spacing, case).</summary>
    bool SameType(string expected, string described);

    /// <summary>
    /// Whether the type a parameter was given agrees with the one the database infers for it: the same family
    /// without a costly or lossy conversion (e.g. varchar against nvarchar does not agree).
    /// </summary>
    bool ParameterTypesAgree(string given, string inferred);
}
