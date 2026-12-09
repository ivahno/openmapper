using System.Diagnostics.CodeAnalysis;

namespace OpenAutoMapper.Samples.OData;

// What a developer writes: a flags enum, stored as its number (smallint), filtered with `has`.
[Flags]
[SuppressMessage("Design", "CA1028:Enum storage should be Int32", Justification = "Stored as smallint.")]
public enum OrderTags : short
{
    None = 0,
    Gift = 1,
    Express = 2,
    Fragile = 4,
    International = 8,
}
