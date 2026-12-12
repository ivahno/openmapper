namespace OpenAutoMapper.OData;

/// <summary>
/// Marks a <c>partial</c> view model as an OData entity type. The OData generator implements
/// <see cref="IODataEntity{TSelf}"/> on it: the member table and a JSON writer for the selected members (the service
/// composes <c>$metadata</c> from the member table). The view model is never constructed. The key is the member marked <c>[Key]</c> (System.ComponentModel.DataAnnotations), else the one named
/// <c>Id</c>. A navigation joins on a foreign key: <c>XId</c> on this type for a single-valued navigation <c>X</c>, this
/// type's name (without a Dto, ViewModel or Model suffix) plus <c>Id</c> on the target for a collection, or the member
/// <c>[ForeignKey]</c> (System.ComponentModel.DataAnnotations.Schema) names. The entity set's name is given where it is
/// mapped.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class ODataEntityAttribute : Attribute
{
    /// <summary>
    /// How the type's members are named in OData (payloads, <c>$metadata</c>, query identifiers): when set, it wins over
    /// the assembly's <see cref="ODataNamingAttribute"/>; <c>[JsonPropertyName]</c> wins over both.
    /// </summary>
    public ODataNamingPolicy Naming { get; set; }
}

/// <summary>How the OData generator names members that have no <c>[JsonPropertyName]</c>.</summary>
public enum ODataNamingPolicy
{
    /// <summary>The C# name, as declared (the default).</summary>
    AsDeclared = 0,

    /// <summary>
    /// Lower camel case, as Microsoft.OData.ModelBuilder's <c>EnableLowerCamelCase()</c> writes it, so a service that
    /// replaces one built with it keeps its names: <c>CustomerName</c> is <c>customerName</c>, <c>HTTPStatus</c> is
    /// <c>httpStatus</c>, <c>ID</c> is <c>id</c>, <c>MyURL</c> is <c>myurl</c>. System.Text.Json's
    /// <c>JsonNamingPolicy.CamelCase</c> names the same except when the name's second character isn't upper case and two
    /// upper-case ones follow it, or one that ends the name (<c>MyURL</c>: <c>myURL</c>; <c>B2BOrder</c>: <c>b2BOrder</c>,
    /// here <c>b2bOrder</c>; <c>A_B</c>); a
    /// <c>[JsonPropertyName]</c> settles such a member. Applies to scalar members and navigations, not to type names. A
    /// value other than <see cref="CamelCase"/> means <see cref="AsDeclared"/>.
    /// </summary>
    CamelCase = 1,
}

/// <summary>
/// The naming of every <c>[ODataEntity]</c> type in the assembly (<c>[assembly: ODataNaming(ODataNamingPolicy.CamelCase)]</c>),
/// unless a type sets <see cref="ODataEntityAttribute.Naming"/>; <c>[JsonPropertyName]</c> wins over both. Two members
/// that the policy gives one name are an error (OMODATA005).
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false, Inherited = false)]
public sealed class ODataNamingAttribute(ODataNamingPolicy policy) : Attribute
{
    public ODataNamingPolicy Policy { get; } = policy;
}

/// <summary>Leaves a member out of the OData contract: not selectable, filterable, sortable or written.</summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
public sealed class ODataIgnoreAttribute : Attribute
{
}
