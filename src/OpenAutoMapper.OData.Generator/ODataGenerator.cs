using System;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace OpenAutoMapper.OData.Generator;

/// <summary>
/// Implements IODataEntity&lt;TSelf&gt; on every partial view model marked [ODataEntity] (ADR 0004 D2): the member table
/// and the select-mask JSON writer. Each type is read into equatable data, so an edit elsewhere leaves its output cached.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class ODataGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var read = context.SyntaxProvider.ForAttributeWithMetadataName(
                ODataMembers.EntityAttribute,
                static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
                static (ctx, ct) => EntityReader.Read(ctx, ct))
            .WithTrackingName("ODataEntities");

        // [assembly: ODataNaming(…)] may be in any file: read where it is declared so edits elsewhere stay cached, then
        // applied to each type's names.
        var assemblyNaming = context.SyntaxProvider.ForAttributeWithMetadataName(
                ODataMembers.NamingAttribute,
                static (node, _) => node is CompilationUnitSyntax,
                static (ctx, _) => ctx.Attributes.FirstOrDefault()?.ConstructorArguments.FirstOrDefault().Value is int policy ? policy : 0)
            .Collect()
            .Select(static (all, _) => all.IsEmpty ? 0 : all[0])
            .WithTrackingName("ODataNaming");
        var entities = read.Combine(assemblyNaming)
            .Select(static (pair, _) => EntityReader.Resolve(pair.Left, pair.Right))
            .WithTrackingName("ODataResolved");

        context.RegisterSourceOutput(entities, static (spc, result) =>
        {
            foreach (var diagnostic in result.Diagnostics)
            {
                var descriptor = Descriptor(diagnostic.Id);
                spc.ReportDiagnostic(Diagnostic.Create(descriptor, diagnostic.Location.ToLocation(), diagnostic.Arguments.Items.Cast<object>().ToArray()));
            }

            if (result.Entity is { } entity)
            {
                spc.AddSource(entity.HintName, ODataEmitter.Emit(entity));
            }
            else if (result.Shell is { } shell)
            {
                spc.AddSource(shell.HintName, ODataEmitter.EmitShell(shell));
            }
        });

        // OMODATA010: the OData names the types take in $metadata (each entity type, and each enum type at the entity that
        // uses it), across the compilation. Two C# types with one name are an error: $metadata would list one of them.
        var names = entities
            .SelectMany(static (result, _) => result.Entity is not { } e
                ? Enumerable.Empty<ODataName>()
                : e.Enums.Select(en => new ODataName(en.EdmNamespace + "." + en.Name, en.TypeName, e.Location)).Prepend(new ODataName(e.EdmNamespace + "." + e.Name, e.TypeName, e.Location)))
            .Collect()
            .WithTrackingName("ODataNames");
        context.RegisterSourceOutput(names, static (spc, all) =>
        {
            foreach (var group in all.GroupBy(n => n.FullName))
            {
                var types = group.Select(n => n.TypeName).Distinct().ToList();
                if (types.Count < 2)
                {
                    continue;
                }

                foreach (var name in group.Distinct())
                {
                    var other = types.First(t => t != name.TypeName);
                    spc.ReportDiagnostic(Diagnostic.Create(ODataDiagnostics.SameName, name.Location.ToLocation(), Display(name.TypeName), Display(other), name.FullName));
                }
            }
        });
    }

    private static string Display(string typeName) => typeName.StartsWith("global::", StringComparison.Ordinal) ? typeName.Substring(8) : typeName;

    private static DiagnosticDescriptor Descriptor(string id) => id switch
    {
        "OMODATA001" => ODataDiagnostics.NotPartial,
        "OMODATA002" => ODataDiagnostics.Generic,
        "OMODATA003" => ODataDiagnostics.NoKey,
        "OMODATA004" => ODataDiagnostics.UnsupportedMember,
        "OMODATA005" => ODataDiagnostics.DuplicateName,
        "OMODATA006" => ODataDiagnostics.StaticOrAbstract,
        "OMODATA008" => ODataDiagnostics.InvalidName,
        "OMODATA009" => ODataDiagnostics.NoForeignKey,
        _ => throw new ArgumentOutOfRangeException(nameof(id), id, "No descriptor for this id."),
    };
}
