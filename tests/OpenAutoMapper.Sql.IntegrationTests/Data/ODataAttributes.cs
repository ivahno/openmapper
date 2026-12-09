using System;

// OData's [ODataEntity], which the SQL generators match by metadata name (ADR 0004 D8): a SqlSource<T>'s columns are
// T's OData members, and a member typed as an [ODataEntity] (or a collection of one) is a navigation, bound to no column.
// This project doesn't reference OpenAutoMapper.OData.
namespace OpenAutoMapper.OData;

[AttributeUsage(AttributeTargets.Class)]
internal sealed class ODataEntityAttribute : Attribute
{
}
