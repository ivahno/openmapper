#nullable enable

using System;

namespace OpenAutoMapper;

/// <summary>
/// Names the source member this destination property maps from, as AutoMapper's
/// <c>[SourceMember]</c> annotation does; a dotted path follows navigations ("Team.Title").
/// Equivalent to <see cref="MapFromAttribute"/>; an unresolvable name is error OM1060.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class SourceMemberAttribute : Attribute
{
    public SourceMemberAttribute(string name)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
    }

    /// <summary>
    /// The source member name or dotted path.
    /// </summary>
    public string Name { get; }
}
