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
    /// <para>
    /// The hook must not write to the response: the body is written after it, and what it writes breaks the response.
    /// The status, <c>Content-Type</c> and <c>Content-Length</c> are set after it too; other headers it sets are sent.
    /// When the key isn't in <c>$select</c> the query reads it after the selected columns; when it is, the rows are read
    /// without <c>CommandBehavior.SequentialAccess</c>, which providers then buffer a row at a time.
    /// </para>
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

/// <summary>
/// The key of one row: its key members' values as stored, in the key's order, typed as <see cref="ODataRow"/> types them
/// (an enum member's value is its underlying number as a <c>long</c>; a <c>DateTime</c> is the stored value, not moved to
/// the service's time zone). A value is null when the column held NULL (a view that can return a row without a key).
/// Equal when the values are.
/// </summary>
public sealed class ODataKey : IEquatable<ODataKey>
{
    private readonly object?[] _values;
    private ReadOnlyCollection<object?>? _readOnly;

    /// <summary>A key of these values: for testing a hook. <c>new ODataKey(null)</c> is a key of one null value.</summary>
    public ODataKey(params object?[]? values)
    {
        _values = values is null ? [null] : (object?[])values.Clone();
    }

    private ODataKey(object?[] ownedValues, bool _)
    {
        _values = ownedValues;
    }

    /// <summary>Wraps a freshly allocated array without cloning it.</summary>
    internal static ODataKey FromOwned(object?[] values) => new(values, false);

    /// <summary>One value per key member.</summary>
    public IReadOnlyList<object?> Values => _readOnly ??= Array.AsReadOnly(_values);

    /// <summary>The value of a key of one member (the usual case).</summary>
    /// <exception cref="InvalidOperationException">The key has more than one member.</exception>
    public object? Value => _values.Length switch
    {
        1 => _values[0],
        0 => throw new InvalidOperationException("The key has no member."),
        _ => throw new InvalidOperationException("The key has more than one member; read Values."),
    };

    /// <inheritdoc/>
    public bool Equals(ODataKey? other)
    {
        if (other is null || other._values.Length != _values.Length)
        {
            return false;
        }

        for (var i = 0; i < _values.Length; i++)
        {
            if (!Equals(_values[i], other._values[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as ODataKey);

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var value in _values)
        {
            hash.Add(value);
        }

        return hash.ToHashCode();
    }

    /// <summary>The values, comma-separated, in invariant culture, for logs: not an identity (a value can hold a comma).</summary>
    public override string ToString() => string.Join(",", _values.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)));
}
