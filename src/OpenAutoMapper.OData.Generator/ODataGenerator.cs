using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace OpenAutoMapper.OData.Generator;

/// <summary>
/// Implements IODataEntity&lt;TSelf&gt; on every partial view model marked [ODataEntity] (ADR 0004 D2): the member table,
/// the select-mask JSON writer, the reader and the CSDL fragments. Each type is read into equatable data, so an edit
/// elsewhere leaves its output cached.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class ODataGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var entities = context.SyntaxProvider.ForAttributeWithMetadataName(
                EntityReader.EntityAttribute,
                static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
                static (ctx, ct) => EntityReader.Read(ctx, ct))
            .WithTrackingName("ODataEntities");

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
        });
    }

    private static DiagnosticDescriptor Descriptor(string id) => id switch
    {
        "OMODATA001" => ODataDiagnostics.NotPartial,
        "OMODATA002" => ODataDiagnostics.Generic,
        "OMODATA003" => ODataDiagnostics.NoKey,
        "OMODATA004" => ODataDiagnostics.UnsupportedMember,
        "OMODATA005" => ODataDiagnostics.DuplicateName,
        "OMODATA006" => ODataDiagnostics.StaticOrAbstract,
        "OMODATA007" => ODataDiagnostics.NoConstructor,
        "OMODATA008" => ODataDiagnostics.InvalidName,
        _ => ODataDiagnostics.NoForeignKey,
    };
}
