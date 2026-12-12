#nullable enable

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Data.Common;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OpenAutoMapper.Sql.Composition;

// The composition dialect each provider package implements (ADR 0002, ADR 0004 D3). The provider-neutral composer
// (OpenAutoMapper.OData) writes SQL only through it: identifiers from generated metadata, client values as typed
// parameters. Not meant for application code.

/// <summary>Canonical functions the composer can ask a dialect to write (OData 4.01 Part 2 §5.1.1.7–§5.1.1.11).</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public enum ScalarFunction
{
    ToLower,
    ToUpper,
    Trim,
    Length,
    IndexOf,
    Substring,
    Concat,
    Year,
    Month,
    Day,
    Hour,
    Minute,
    Second,
    Date,
    Time,
    Now,
    Round,
    Floor,
    Ceiling,

    /// <summary>
    /// The server's current time as wall-clock time (a timestamp without zone) in a time zone: its UTC clock plus the
    /// zone's current offset, in seconds, the one argument (an integer). No zone id is sent, so any zone works.
    /// </summary>
    LocalNow,
}

[EditorBrowsable(EditorBrowsableState.Never)]
public enum AggregateKind
{
    Sum,
    Average,
    Min,
    Max,
    CountDistinct,
    Count,
}

[EditorBrowsable(EditorBrowsableState.Never)]
public interface ISqlDialect
{
    /// <summary>Quotes an identifier taken from generated metadata (never from client input).</summary>
    void AppendIdentifier(StringBuilder sb, string identifier);

    /// <summary>Parameters of a whole round trip. SQL Server shares one named set across the statements of a command.</summary>
    ParameterScope CreateBatchScope();

    /// <summary>Parameters of one statement: PostgreSQL numbers $1… per batch command; SQL Server returns the batch scope.</summary>
    ParameterScope CreateStatementScope(ParameterScope batchScope);

    /// <summary>Whether OFFSET/FETCH needs an ORDER BY (SQL Server); the composer then writes <c>ORDER BY (SELECT NULL)</c>.</summary>
    bool PagingNeedsOrderBy { get; }

    /// <summary>Appends the paging clause after ORDER BY. <paramref name="skip"/> is null when 0.</summary>
    void AppendPaging(SqlWriter writer, SqlParam take, SqlParam? skip);

    /// <summary>
    /// Appends a canonical function call; each argument writes itself, exactly once (arguments nest, so a template
    /// that wrote one twice would double the SQL per level). <paramref name="argumentKind"/> is the kind of the first
    /// argument (date parts of a DateTimeOffset are taken in UTC; of a DateTime, as stored). The call must return null
    /// when an argument is null. The composer writes round, floor and ceiling of an integer itself.
    /// </summary>
    void AppendFunction(SqlWriter writer, ScalarFunction scalarFunction, ValueKind argumentKind, ReadOnlySpan<Action<SqlWriter>> arguments);

    /// <summary>
    /// Appends an aggregate call; <paramref name="argument"/> is null for <c>$count</c>. The result has the kind
    /// the OData query plan gives (casts where the database differs), so both providers agree.
    /// </summary>
    void AppendAggregate(SqlWriter writer, AggregateKind aggregate, ValueKind source, Action<SqlWriter>? argument);

    /// <summary>OData sorts nulls first ascending and last descending; appends what the database needs for that.</summary>
    void AppendNullOrdering(StringBuilder sb, bool descending, bool nullable);

    /// <summary>A predicate that is always true or always false.</summary>
    string Constant(bool value);

    /// <summary>Runs the statements in one round trip; result sets come back in statement order.</summary>
    Task<ComposedReader> ExecuteReaderAsync(ISqlSession session, IReadOnlyList<ComposedStatement> statements, ParameterScope batchScope, CancellationToken cancellationToken);

    /// <summary>Runs the statements in one round trip with a <see cref="CommandBehavior"/> hint (used for single-statement queries).</summary>
    Task<ComposedReader> ExecuteReaderAsync(ISqlSession session, IReadOnlyList<ComposedStatement> statements, ParameterScope batchScope, CommandBehavior behavior, CancellationToken cancellationToken) =>
        ExecuteReaderAsync(session, statements, batchScope, cancellationToken);

    /// <summary>
    /// Whether the database rejected the data the composed expressions met (division by zero, an arithmetic overflow, an
    /// invalid function argument): a client error, reported as 400, not a server failure.
    /// </summary>
    bool IsDataError(DbException exception);

    /// <summary>
    /// Whether the command ran past a timeout: the session's command timeout, or one the database enforces (a statement
    /// or lock timeout). Reported as 503, not as a server failure.
    /// </summary>
    bool IsTimeout(DbException exception);

    /// <summary>
    /// Whether <paramref name="exception"/>, thrown while opening <paramref name="connection"/> after <paramref name="waited"/>,
    /// means no connection could be had in time: the pool had none free, or the server didn't answer. The service is
    /// busy, not failing: reported as 503 with Retry-After. A refused connection or a configuration error is not this.
    /// </summary>
    bool IsOpenTimeout(Exception exception, DbConnection connection, TimeSpan waited);
}

/// <summary>Allocates placeholders for <see cref="SqlParam"/> instances and creates the typed provider parameters.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public abstract class ParameterScope
{
    private List<(string Placeholder, SqlParam Parameter)>? _described;

    /// <summary>Whether <see cref="Registered"/> records entries for <see cref="Describe"/> (only needed for Debug SQL logs and tests).</summary>
    public bool RecordDescriptions { get; set; } = true;

    /// <summary>The placeholder for <paramref name="parameter"/>, registering it on first use.</summary>
    public abstract string Placeholder(SqlParam parameter);

    public abstract IReadOnlyList<DbParameter> Parameters { get; }

    /// <summary>Each placeholder and its parameter as sent, in the order they were registered (logs and tests).</summary>
    public IReadOnlyList<(string Placeholder, SqlParam Parameter)> Describe() =>
        _described ?? (IReadOnlyList<(string, SqlParam)>)Array.Empty<(string, SqlParam)>();

    /// <summary>Records a parameter the scope has just registered, for <see cref="Describe"/>.</summary>
    protected void Registered(string placeholder, SqlParam parameter)
    {
        if (RecordDescriptions)
        {
            (_described ??= new List<(string, SqlParam)>()).Add((placeholder, parameter));
        }
    }
}

[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record ComposedStatement(string Sql, ParameterScope Scope);

/// <summary>A reader together with the command or batch that owns it.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ComposedReader : IAsyncDisposable
{
    private readonly IAsyncDisposable _owner;

    public ComposedReader(DbDataReader reader, IAsyncDisposable owner)
    {
        Reader = reader;
        _owner = owner;
    }

    public DbDataReader Reader { get; }

    /// <summary>
    /// Cancels the command or batch, for a caller that stops reading before the end: disposed without it, SqlClient and
    /// Npgsql read every remaining row first. The provider may then fail the reader's disposal with its cancellation error.
    /// </summary>
    public void Cancel()
    {
        switch (_owner)
        {
            case DbCommand command:
                command.Cancel();
                break;
            case DbBatch batch:
                batch.Cancel();
                break;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Reader.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            await _owner.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>SQL text plus a parameter scope: identifiers only from metadata, client values only as parameters.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SqlWriter
{
    public SqlWriter(ISqlDialect dialect, ParameterScope scope, StringBuilder? sb = null)
    {
        Dialect = dialect;
        Scope = scope;
        Sb = sb ?? new StringBuilder(512);
    }

    public StringBuilder Sb { get; }

    public ISqlDialect Dialect { get; }

    public ParameterScope Scope { get; }

    public SqlWriter Append(string text)
    {
        Sb.Append(text);
        return this;
    }

    public SqlWriter Append(char c)
    {
        Sb.Append(c);
        return this;
    }

    public SqlWriter Identifier(string name)
    {
        Dialect.AppendIdentifier(Sb, name);
        return this;
    }

    /// <summary><c>alias.column</c>; the alias is composer-generated.</summary>
    public SqlWriter Column(string alias, string column)
    {
        Sb.Append(alias).Append('.');
        Dialect.AppendIdentifier(Sb, column);
        return this;
    }

    public SqlWriter Param(SqlParam parameter)
    {
        Sb.Append(Scope.Placeholder(parameter));
        return this;
    }

    /// <summary><c>name(arg, arg, …)</c>, each argument written once.</summary>
    public SqlWriter Call(string name, ReadOnlySpan<Action<SqlWriter>> arguments)
    {
        Sb.Append(name).Append('(');
        for (var i = 0; i < arguments.Length; i++)
        {
            if (i > 0)
            {
                Sb.Append(", ");
            }

            arguments[i](this);
        }

        Sb.Append(')');
        return this;
    }

    /// <summary>Writes a base query, each parameter slot as this scope's placeholder.</summary>
    public SqlWriter Template(SqlTemplate template, SqlParam[] values)
    {
        for (var i = 0; i < template.Slots.Length; i++)
        {
            Sb.Append(template.Segments[i]);
            Param(values[template.Slots[i]]);
        }

        Sb.Append(template.Segments[template.Segments.Length - 1]);
        return this;
    }

    public override string ToString() => Sb.ToString();
}
