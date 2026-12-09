using System.Data.Common;
using System.Text.Json;

namespace OpenAutoMapper.OData;

/// <summary>
/// What the OData generator implements on an <c>[ODataEntity]</c> partial view model (ADR 0004 D2). Static abstract
/// members: no registry, reflection or module initializer, and it works when the view model is in another project.
/// </summary>
public interface IODataEntity<TSelf> where TSelf : IODataEntity<TSelf>
{
    /// <summary>The member table: names, kinds, key, navigations, CSDL fragment.</summary>
    static abstract ODataEntityType EntityType { get; }

    /// <summary>
    /// Writes the selected scalar members of the current row as JSON properties, in declaration order.
    /// <paramref name="ordinals"/> is indexed by <see cref="ODataMember.Index"/>: the reader ordinal of a selected
    /// member, or -1. Navigations are written by the caller.
    /// </summary>
    static abstract void WriteSelected(Utf8JsonWriter writer, DbDataReader reader, ReadOnlySpan<int> ordinals);

    /// <summary>
    /// Creates a view model from the current row: members with an ordinal of -1 keep their defaults, and navigations
    /// stay as initialized.
    /// </summary>
    static abstract TSelf Read(DbDataReader reader, ReadOnlySpan<int> ordinals);
}
