#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace OpenAutoMapper.Sql.Schema;

/// <summary>An assembly-level attribute's arguments, whichever way they were read. Arrays are lists.</summary>
internal sealed record AttributeEntry(string TypeName, IReadOnlyList<object?> Positional, IReadOnlyDictionary<string, object?> Named)
{
    public static AttributeEntry From(CustomAttributeData attribute) =>
        new(
            attribute.AttributeType.FullName ?? "",
            attribute.ConstructorArguments.Select(Value).ToList(),
            attribute.NamedArguments.ToDictionary(n => n.MemberName, n => Value(n.TypedValue)));

    public string? Text(string key) => Named.TryGetValue(key, out var value) ? value as string : null;

    public bool Flag(string key) => Named.TryGetValue(key, out var value) && value is true;

    public IReadOnlyList<T> Array<T>(string key) =>
        Named.TryGetValue(key, out var value) && value is IReadOnlyList<object?> list ? list.Select(i => (T)i!).ToList() : [];

    private static object? Value(CustomAttributeTypedArgument argument) =>
        argument.Value is IEnumerable<CustomAttributeTypedArgument> items ? items.Select(Value).ToList() : argument.Value;
}

/// <summary>
/// Reads OpenAutoMapper.Sql's assembly attributes straight from a DLL's metadata (System.Reflection.Metadata): nothing
/// is loaded, run or resolved, so an assembly built for any runtime and against any package versions can be read.
/// </summary>
internal static class AttributeFile
{
    private const string Namespace = "OpenAutoMapper.Sql";

    /// <summary>The assembly-level attributes of OpenAutoMapper.Sql types (others are not decoded).</summary>
    public static IReadOnlyList<AttributeEntry> Read(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        if (!pe.HasMetadata)
        {
            throw new BadImageFormatException($"{path} is not a .NET assembly.");
        }

        var reader = pe.GetMetadataReader();
        if (!reader.IsAssembly)
        {
            throw new BadImageFormatException($"{path} is a module, not an assembly.");
        }

        var result = new List<AttributeEntry>();
        foreach (var handle in reader.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = reader.GetCustomAttribute(handle);
            var type = TypeName(reader, attribute.Constructor);
            if (type is null || !type.StartsWith(Namespace + ".", StringComparison.Ordinal))
            {
                continue;
            }

            var value = attribute.DecodeValue(new TypeNames());
            result.Add(new AttributeEntry(
                type,
                value.FixedArguments.Select(a => Unwrap(a.Value)).ToList(),
                value.NamedArguments.Where(n => n.Name is not null).ToDictionary(n => n.Name!, n => Unwrap(n.Value))));
        }

        return result;
    }

    /// <summary>The simple names of the assemblies <paramref name="path"/> references.</summary>
    public static IReadOnlyList<string> References(string path)
    {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        return reader.AssemblyReferences.Select(h => reader.GetString(reader.GetAssemblyReference(h).Name)).ToList();
    }

    private static object? Unwrap(object? value) =>
        value is ImmutableArray<CustomAttributeTypedArgument<string>> items ? items.Select(i => Unwrap(i.Value)).ToList() : value;

    private static string? TypeName(MetadataReader reader, EntityHandle constructor)
    {
        switch (constructor.Kind)
        {
            case HandleKind.MemberReference:
                var parent = reader.GetMemberReference((MemberReferenceHandle)constructor).Parent;
                if (parent.Kind == HandleKind.TypeReference)
                {
                    var reference = reader.GetTypeReference((TypeReferenceHandle)parent);
                    return reader.GetString(reference.Namespace) + "." + reader.GetString(reference.Name);
                }

                return null;
            case HandleKind.MethodDefinition:
                var definition = reader.GetTypeDefinition(reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType());
                return reader.GetString(definition.Namespace) + "." + reader.GetString(definition.Name);
            default:
                return null;
        }
    }

    /// <summary>Enough of a type provider for string, bool and array arguments (all the registry uses).</summary>
    private sealed class TypeNames : ICustomAttributeTypeProvider<string>
    {
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();

        public string GetSystemType() => "System.Type";

        public string GetSZArrayType(string elementType) => elementType + "[]";

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
            reader.GetString(reader.GetTypeDefinition(handle).Name);

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
            reader.GetString(reader.GetTypeReference(handle).Name);

        public string GetTypeFromSerializedName(string name) => name;

        public PrimitiveTypeCode GetUnderlyingEnumType(string type) => PrimitiveTypeCode.Int32;

        public bool IsSystemType(string type) => type == "System.Type";
    }
}
