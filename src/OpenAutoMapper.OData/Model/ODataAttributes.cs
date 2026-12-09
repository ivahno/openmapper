namespace OpenAutoMapper.OData;

/// <summary>
/// Marks a <c>partial</c> view model as an OData entity type. The OData generator implements
/// <see cref="IODataEntity{TSelf}"/> on it: the member table, a JSON writer for the selected members, a reader, and
/// its CSDL. The key is the member marked <c>[Key]</c> (System.ComponentModel.DataAnnotations), else the one named
/// <c>Id</c>. A navigation joins on a foreign key: <c>XId</c> on this type for a single-valued navigation <c>X</c>, this
/// type's name (without a Dto, ViewModel or Model suffix) plus <c>Id</c> on the target for a collection, or the member
/// <c>[ForeignKey]</c> (System.ComponentModel.DataAnnotations.Schema) names. The entity set's name is given where it is
/// mapped.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class ODataEntityAttribute : Attribute
{
}

/// <summary>Leaves a member out of the OData contract: not selectable, filterable, sortable or written.</summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
public sealed class ODataIgnoreAttribute : Attribute
{
}
