using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using OpenAutoMapper.Generator.Pipeline.Matching;

namespace OpenAutoMapper.Generator.Pipeline;

/// <summary>
/// Source member paths ("Nav.Prop"). A segment whose type is a reference type can be null at runtime; the path
/// records that with "?." after it ("Nav?.Prop"; a struct segment keeps "."). In-memory maps guard those segments and,
/// when one is null, give the member what a null source value gives (AutoMapper's behaviour); projections ignore the
/// marks (expression trees can't use "?." and the database applies its own null semantics).
/// </summary>
internal static class SourcePaths
{
    /// <summary>The path with "?." after every reference-typed segment but the last.</summary>
    public static string MarkNullableSegments(List<IPropertySymbol> sourceProperties, string path)
    {
        var segments = path.Split('.');
        if (segments.Length < 2)
            return path;

        var marked = new StringBuilder(segments[0]);
        var properties = sourceProperties;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            var property = properties.FirstOrDefault(p => string.Equals(p.Name, segments[i], StringComparison.Ordinal));
            if (property is null)
                return path;

            marked.Append(property.Type.IsReferenceType ? "?." : ".").Append(segments[i + 1]);
            properties = property.Type is INamedTypeSymbol named
                ? TypeSymbolHelper.GetAllPublicProperties(named)
                : new List<IPropertySymbol>();
        }

        return marked.ToString();
    }

    /// <summary>The path without null marks ("Nav.Prop").</summary>
    public static string Plain(string path) => path.Replace("?.", ".");

    /// <summary>Member access on <paramref name="root"/> with every guarded segment asserted non-null ("source.Nav!.Prop").</summary>
    public static string Access(string root, string path) => $"{root}.{path.Replace("?.", "!.")}";

    /// <summary>"source.Nav is not null && ..." for every guarded segment, or null when the path needs no guard.</summary>
    public static string? NullChecks(string root, string path)
    {
        var checks = new List<string>();
        for (var index = path.IndexOf("?.", StringComparison.Ordinal); index >= 0; index = path.IndexOf("?.", index + 2, StringComparison.Ordinal))
        {
            checks.Add($"{Access(root, path.Substring(0, index))} is not null");
        }

        return checks.Count == 0 ? null : string.Join(" && ", checks);
    }

    /// <summary>
    /// The conversion of the member at <paramref name="path"/>, guarded: when a reference segment is null,
    /// yields <paramref name="fallback"/> instead of dereferencing or passing null into conversions such as
    /// <c>Enum.Parse</c> or <c>.ToString()</c>.
    /// </summary>
    public static string Guarded(string root, string path, string fallback, Func<string, string> convert)
    {
        var checks = NullChecks(root, path);
        var converted = convert(Access(root, path));
        return checks is null ? converted : $"({checks} ? {converted} : {fallback})";
    }
}
