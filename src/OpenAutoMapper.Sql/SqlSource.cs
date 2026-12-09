#nullable enable

using System.ComponentModel;
using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.Sql;

/// <summary>
/// A build-time-checked base query bound to a session and its parameter values, not yet run (ADR 0004 D3).
/// A <c>[Sql]</c> method returns it; OData composes around it (<c>SELECT … FROM (&lt;base&gt;) AS q WHERE …</c>).
/// Created only by generated code.
/// </summary>
public sealed class SqlSource<T> : SqlSource
{
    [EditorBrowsable(EditorBrowsableState.Never)]
    public SqlSource(ISqlSession session, ISqlDialect dialect, SqlSourceDescription description, SqlParam[] parameters)
        : base(session, dialect, description, parameters)
    {
    }
}
