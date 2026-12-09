#nullable enable

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data.Common;
using System.Globalization;

namespace OpenAutoMapper.Sql.Composition;

/// <summary>The untyped view of <see cref="SqlSource{T}"/> the composer works with.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public abstract class SqlSource
{
    protected SqlSource(ISqlSession session, ISqlDialect dialect, SqlSourceDescription description, SqlParam[] parameters)
    {
        Session = session ?? throw new ArgumentNullException(nameof(session));
        Dialect = dialect ?? throw new ArgumentNullException(nameof(dialect));
        Description = description ?? throw new ArgumentNullException(nameof(description));
        Parameters = parameters ?? throw new ArgumentNullException(nameof(parameters));
    }

    // Hidden member by member too: SqlSource<T>, which users see, inherits them.
    [EditorBrowsable(EditorBrowsableState.Never)]
    public ISqlSession Session { get; }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public ISqlDialect Dialect { get; }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public SqlSourceDescription Description { get; }

    /// <summary>One value per base parameter, in the order the template slots index.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public SqlParam[] Parameters { get; }
}

/// <summary>
/// The constant part of a base query, emitted once per <c>[Sql]</c> method by the provider generator: the SQL cut at
/// its parameters (so composition never rewrites SQL text), an optional hoisted <c>WITH</c> prefix (SQL Server can't
/// nest a CTE in a derived table), and each result column bound to the member of the view model it fills.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SqlSourceDescription
{
    private readonly Dictionary<string, SqlSourceColumn> _byMember;

    public SqlSourceDescription(string name, SqlTemplate sql, SqlSourceColumn[] columns, SqlTemplate? with = null)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        Sql = sql ?? throw new ArgumentNullException(nameof(sql));
        Columns = columns ?? throw new ArgumentNullException(nameof(columns));
        With = with;
        _byMember = new Dictionary<string, SqlSourceColumn>(columns.Length, StringComparer.Ordinal);
        foreach (var column in columns)
        {
            _byMember.Add(column.Member, column);
        }
    }

    /// <summary>The method, e.g. "OrderData.Orders"; for logs and errors.</summary>
    public string Name { get; }

    /// <summary>The base <c>SELECT</c> (without a hoisted <c>WITH</c>).</summary>
    public SqlTemplate Sql { get; }

    /// <summary>The CTE list of a hoisted <c>WITH</c> (the text after <c>WITH</c>), or null.</summary>
    public SqlTemplate? With { get; }

    /// <summary>Result columns in SELECT order, each bound to a member of the view model.</summary>
    public SqlSourceColumn[] Columns { get; }

    /// <summary>The column bound to a C# member name, or null (a navigation or ignored member).</summary>
    public SqlSourceColumn? FindColumn(string member) => _byMember.TryGetValue(member, out var column) ? column : null;
}

/// <summary>
/// A result column of the base query: the C# member it fills, its name in the base (always unique), its store type
/// as the database names it ("integer", "nvarchar(100)"; empty when unknown) and whether it can be null (true when
/// unknown).
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record SqlSourceColumn(string Member, string Name, string StoreType, bool Nullable);

/// <summary>
/// SQL text split at its parameters: <c>Segments[0] slot(Slots[0]) Segments[1] … slot(Slots[n-1]) Segments[n]</c>.
/// A slot is rendered as the dialect's placeholder for the parameter, so the same base can appear several times in
/// one statement (a parent page and a child source) with each parameter numbered or named where it lands.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SqlTemplate
{
    public SqlTemplate(string[] segments, int[] slots)
    {
        Segments = segments ?? throw new ArgumentNullException(nameof(segments));
        Slots = slots ?? throw new ArgumentNullException(nameof(slots));
        if (segments.Length != slots.Length + 1)
        {
            throw new ArgumentException("segments.Length must be slots.Length + 1.", nameof(segments));
        }
    }

    public string[] Segments { get; }

    /// <summary>Index into <see cref="SqlSource.Parameters"/> for each slot.</summary>
    public int[] Slots { get; }
}

/// <summary>The value kinds the composer and the OData model work with; each maps to one typed provider parameter.</summary>
/// <remarks>The members are named after the CLR types they stand for, on purpose.</remarks>
#pragma warning disable CA1720 // Identifier contains type name: these are the type names.
[EditorBrowsable(EditorBrowsableState.Never)]
public enum ValueKind
{
    Boolean,
    Byte,
    Int16,
    Int32,
    Int64,
    Single,
    Double,
    Decimal,
    String,
    Guid,
    DateTimeOffset,
    DateTime,
    DateOnly,
    TimeOnly,
}
#pragma warning restore CA1720

/// <summary>Questions about <see cref="ValueKind"/> that the composer, the dialects and the OData model share.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class ValueKinds
{
    /// <summary>Byte, Int16, Int32 or Int64.</summary>
    public static bool IsIntegral(ValueKind kind) => kind is ValueKind.Byte or ValueKind.Int16 or ValueKind.Int32 or ValueKind.Int64;
}

/// <summary>A typed value without boxing. <see cref="I64"/> holds integers and booleans, and also carries DateOnly (day number) and TimeOnly (ticks).</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly record struct SqlValue(ValueKind Kind, long I64 = 0, decimal Dec = 0, double Dbl = 0, string? Str = null, DateTimeOffset Time = default, Guid Uuid = default)
{
    public static SqlValue Of(bool v) => new(ValueKind.Boolean, I64: v ? 1 : 0);

    public static SqlValue Of(byte v) => new(ValueKind.Byte, I64: v);

    public static SqlValue Of(short v) => new(ValueKind.Int16, I64: v);

    public static SqlValue Of(int v) => new(ValueKind.Int32, I64: v);

    public static SqlValue Of(long v) => new(ValueKind.Int64, I64: v);

    public static SqlValue Of(float v) => new(ValueKind.Single, Dbl: v);

    public static SqlValue Of(double v) => new(ValueKind.Double, Dbl: v);

    public static SqlValue Of(decimal v) => new(ValueKind.Decimal, Dec: v);

    public static SqlValue Of(string v) => new(ValueKind.String, Str: v ?? throw new ArgumentNullException(nameof(v)));

    public static SqlValue Of(Guid v) => new(ValueKind.Guid, Uuid: v);

    public static SqlValue Of(DateTimeOffset v) => new(ValueKind.DateTimeOffset, Time: v);

    /// <summary>A DateTime is kept as an offset-zero instant with its ticks; its Kind is not preserved.</summary>
    public static SqlValue Of(DateTime v) => new(ValueKind.DateTime, Time: new DateTimeOffset(DateTime.SpecifyKind(v, DateTimeKind.Unspecified), TimeSpan.Zero));

    public static SqlValue Of(DateOnly v) => new(ValueKind.DateOnly, I64: v.DayNumber);

    public static SqlValue Of(TimeOnly v) => new(ValueKind.TimeOnly, I64: v.Ticks);

    public bool Boolean => I64 != 0;

    public DateTime DateTime => Time.DateTime;

    public DateOnly DateOnly => DateOnly.FromDayNumber((int)I64);

    public TimeOnly TimeOnly => new(I64);

    public override string ToString() => Kind switch
    {
        ValueKind.Boolean => Boolean ? "true" : "false",
        ValueKind.Byte or ValueKind.Int16 or ValueKind.Int32 or ValueKind.Int64 => I64.ToString(CultureInfo.InvariantCulture),
        ValueKind.Single or ValueKind.Double => Dbl.ToString("R", CultureInfo.InvariantCulture),
        ValueKind.Decimal => Dec.ToString(CultureInfo.InvariantCulture),
        ValueKind.String => "'" + Str + "'",
        ValueKind.Guid => Uuid.ToString(),
        ValueKind.DateOnly => DateOnly.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        ValueKind.TimeOnly => TimeOnly.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
        ValueKind.DateTime => DateTime.ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
        _ => Time.ToString("O", CultureInfo.InvariantCulture),
    };
}

/// <summary>
/// One parameter of a composed statement. Identity matters: the same instance used twice in one statement
/// (PostgreSQL) or one command (SQL Server) becomes one placeholder.
/// <list type="bullet">
/// <item>A <b>client value</b> (<see cref="SqlParam(SqlValue, string?)"/>): the dialect creates the typed provider
/// parameter from <see cref="Value"/>, using <see cref="StoreType"/> (the compared column's type) when the value fits it.</item>
/// <item>A <b>base parameter</b> (<see cref="SqlParam(string, Func{DbParameter})"/>): generated code creates the
/// typed provider parameter exactly as the <c>[Sql]</c> method would; the dialect only names it.</item>
/// </list>
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SqlParam
{
    private readonly Func<DbParameter>? _create;

    public SqlParam(SqlValue value, string? storeType = null)
    {
        Value = value;
        StoreType = storeType;
    }

    public SqlParam(string name, Func<DbParameter> create)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        _create = create ?? throw new ArgumentNullException(nameof(create));
    }

    /// <summary>The client value (default for a base parameter).</summary>
    public SqlValue Value { get; }

    public string? StoreType { get; }

    /// <summary>The base query's own parameter name ("tenantId"); null for a client value.</summary>
    public string? Name { get; }

    public bool IsBaseParameter => _create is not null;

    /// <summary>Creates the provider parameter of a base parameter (unnamed; the dialect names it).</summary>
    public DbParameter CreateBaseParameter() =>
        (_create ?? throw new InvalidOperationException("Not a base parameter."))();
}
