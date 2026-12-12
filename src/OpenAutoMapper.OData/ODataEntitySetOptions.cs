using System.Collections.ObjectModel;
using System.Globalization;
using Microsoft.AspNetCore.Http;

namespace OpenAutoMapper.OData;

/// <summary>Options of one entity set (<c>MapEntitySet(name, source, options)</c>).</summary>
public sealed class ODataEntitySetOptions
{
    /// <summary>
    /// Called once for each successful response of the entity set's collection or lookup by key (a 200), after the body
    /// is complete and before it is sent, and awaited: for an audit of which rows a user was shown. The page's keys are
    /// the top-level rows' keys in response order, read even when <c>$select</c> leaves the key out; expanded rows aren't
    /// in them. It isn't called for <c>/$count</c>, <c>$apply</c> (its rows have no keys) or errors. An exception it throws
    /// is logged and dropped: the response is sent as it was.
    /// </summary>
    public Func<ODataPageContext, CancellationToken, ValueTask>? OnPageWritten { get; init; }
}

/// <summary>What <see cref="ODataEntitySetOptions.OnPageWritten"/> is told about a page.</summary>
public sealed class ODataPageContext
{
    internal ODataPageContext(HttpContext httpContext, string entitySet, IReadOnlyList<ODataKey> keys)
    {
        HttpContext = httpContext;
        EntitySet = entitySet;
        Keys = keys;
    }

    /// <summary>The request (its user, route values, services): use it during the call; it ends with the request.</summary>
    public HttpContext HttpContext { get; }

    /// <summary>The entity set's name.</summary>
    public string EntitySet { get; }

    /// <summary>The keys of the rows written, in response order: one for a lookup by key, none for an empty page.</summary>
    public IReadOnlyList<ODataKey> Keys { get; }
}

/// <summary>The key of one row: its key members' values, as stored, in the key's order.</summary>
public sealed class ODataKey
{
    internal ODataKey(object[] values)
    {
        Values = new ReadOnlyCollection<object>(values);
    }

    /// <summary>One value per key member.</summary>
    public IReadOnlyList<object> Values { get; }

    /// <summary>The value of a key of one member (the usual case).</summary>
    /// <exception cref="InvalidOperationException">The key has more than one member.</exception>
    public object Value => Values.Count == 1 ? Values[0] : throw new InvalidOperationException("The key has more than one member; read Values.");

    /// <summary>The values, comma-separated, in invariant culture.</summary>
    public override string ToString() => string.Join(",", Values.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)));
}
