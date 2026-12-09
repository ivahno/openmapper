using Microsoft.CodeAnalysis;

namespace OpenAutoMapper.OData.Generator;

internal static class ODataDiagnostics
{
    private const string Category = "OpenAutoMapper.OData";

    public static readonly DiagnosticDescriptor NotPartial = Error("OMODATA001", "[ODataEntity] type is not partial",
        "'{0}' must be partial so that the OData generator can implement IODataEntity<T> on it");

    public static readonly DiagnosticDescriptor Generic = Error("OMODATA002", "[ODataEntity] type is generic",
        "'{0}' is generic or nested in a generic type; an OData entity type can't be generic");

    public static readonly DiagnosticDescriptor NoKey = Error("OMODATA003", "[ODataEntity] type has no key",
        "'{0}' has no key; mark a non-nullable member [Key] (System.ComponentModel.DataAnnotations) or name it Id");

    public static readonly DiagnosticDescriptor UnsupportedMember = Error("OMODATA004", "Member type not supported by OData",
        "Member '{0}.{1}' has type '{2}', which OData can't expose; mark it [ODataIgnore] (complex types are not supported yet)");

    public static readonly DiagnosticDescriptor DuplicateName = Error("OMODATA005", "Two members have the same OData name",
        "Members '{1}' and '{2}' of '{0}' have the same OData name '{3}'; rename one with [JsonPropertyName] or mark it [ODataIgnore]");

    public static readonly DiagnosticDescriptor StaticOrAbstract = Error("OMODATA006", "[ODataEntity] on a static or abstract type",
        "'{0}' is {1}; [ODataEntity] needs a concrete type");

    public static readonly DiagnosticDescriptor InvalidName = Error("OMODATA008", "OData name is not a valid identifier",
        "The OData name '{1}' of '{0}' is not an OData identifier (a letter or '_', then letters, digits or '_', at most 128 characters)");

    public static readonly DiagnosticDescriptor NoForeignKey = Error("OMODATA009", "Navigation without a usable foreign key",
        "Navigation '{0}.{1}' has no usable foreign key: {2}. Name it with [ForeignKey] (System.ComponentModel.DataAnnotations.Schema) on the navigation, or mark the navigation [ODataIgnore]");

    public static readonly DiagnosticDescriptor SameName = Error("OMODATA010", "Two types have the same OData name",
        "'{0}' and '{1}' have the same OData name '{2}'; $metadata and navigations need one type per name. Rename one, or move it to another namespace (a nested type's OData name is its own name in the namespace).");

    private static DiagnosticDescriptor Error(string id, string title, string message) =>
        new(id, title, message, Category, DiagnosticSeverity.Error, isEnabledByDefault: true);
}
