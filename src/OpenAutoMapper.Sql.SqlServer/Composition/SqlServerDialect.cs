using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.Sql.SqlServer;

/// <summary>
/// The composition dialect of this provider (ADR 0004 D3): what OData's composer needs to write and run SQL here.
/// Generated <c>[Sql]</c> methods that return <c>SqlSource&lt;T&gt;</c> pass <see cref="Instance"/>.
/// </summary>
public sealed class SqlServerDialect : ISqlDialect
{
    private SqlServerDialect()
    {
    }

    public static SqlServerDialect Instance { get; } = new();

    // STUB (contract commit): the OData runtime work replaces every member below.
    public string Name => throw new NotImplementedException();

    public bool PagingNeedsOrderBy => throw new NotImplementedException();

    public string LikeEscapeClause => throw new NotImplementedException();

    public void AppendIdentifier(StringBuilder sb, string identifier) => throw new NotImplementedException();

    public ParameterScope CreateBatchScope() => throw new NotImplementedException();

    public ParameterScope CreateStatementScope(ParameterScope batchScope) => throw new NotImplementedException();

    public void AppendPaging(SqlWriter writer, SqlParam take, SqlParam? skip) => throw new NotImplementedException();

    public string EscapeLike(string literal) => throw new NotImplementedException();

    public void AppendFunction(SqlWriter writer, ScalarFunction scalarFunction, ReadOnlySpan<Action<SqlWriter>> arguments) => throw new NotImplementedException();

    public void AppendAggregate(SqlWriter writer, AggregateKind aggregate, ValueKind source, Action<SqlWriter>? argument) => throw new NotImplementedException();

    public void AppendNullOrdering(StringBuilder sb, bool descending, bool nullable) => throw new NotImplementedException();

    public string Constant(bool value) => throw new NotImplementedException();

    public Task<ComposedReader> ExecuteReaderAsync(ISqlSession session, IReadOnlyList<ComposedStatement> statements, ParameterScope batchScope, CancellationToken cancellationToken) => throw new NotImplementedException();
}
