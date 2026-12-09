using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using OpenAutoMapper.Sql.SqlServer.Generator;

namespace OpenAutoMapper.Sql.SqlServer.Generator.Tests;

internal sealed record GeneratorRun(
    ImmutableArray<Diagnostic> GeneratorDiagnostics,
    ImmutableArray<Diagnostic> CompilationErrors,
    ImmutableArray<Diagnostic> GeneratedCodeWarnings,
    string[] GeneratedSources,
    GeneratorDriver Driver,
    CSharpCompilation Input,
    Compilation Output);

internal static class GeneratorHarness
{
    public const string Metadata = """
        using OpenAutoMapper.Sql;
        [assembly: SqlMetadata]
        [assembly: SqlColumn("dbo", "Item", "ItemId", "int", IsKey = true, IsIdentity = true)]
        [assembly: SqlColumn("dbo", "Item", "Sku", "varchar(20)")]
        [assembly: SqlColumn("dbo", "Item", "Name", "nvarchar(200)", IsNullable = true)]
        [assembly: SqlColumn("dbo", "Item", "WarehouseCode", "varchar(10)")]
        [assembly: SqlColumn("dbo", "Item", "Price", "decimal(12,2)")]
        [assembly: SqlColumn("dbo", "Item", "CreatedAt", "datetime2(7)")]
        [assembly: SqlColumn("dbo", "Item", "ShippedOn", "date", IsNullable = true)]
        [assembly: SqlColumn("dbo", "Item", "IsActive", "bit")]
        [assembly: SqlColumn("dbo", "Item", "Quantity", "smallint")]
        [assembly: SqlColumn("dbo", "Item", "StockedAt", "time(0)", IsNullable = true)]
        [assembly: SqlColumn("dbo", "Item", "Grade", "tinyint")]
        [assembly: SqlColumn("dbo", "Item", "RV", "rowversion", IsRowVersion = true)]
        [assembly: SqlColumn("dbo", "Warehouse", "WarehouseCode", "varchar(10)", IsKey = true)]
        [assembly: SqlColumn("dbo", "Warehouse", "Display Name", "nvarchar(100)", IsNullable = true)]
        [assembly: SqlColumn("dbo", "Warehouse", "Region.Code", "char(3)")]
        [assembly: SqlColumn("dbo", "Shipment", "ShipmentNo", "varchar(16)", IsKey = true)]
        [assembly: SqlColumn("dbo", "Shipment", "ItemId", "int")]
        [assembly: SqlColumn("dbo", "Shipment", "Quantity", "int")]
        [assembly: SqlColumn("dbo", "Shipment", "RV", "rowversion", IsRowVersion = true)]
        """;

    public const string Usings = """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using OpenAutoMapper.Sql;
        """;

    /// <summary>
    /// OData's two attributes, which the SQL generators match by metadata name (ADR 0004 D8: a SqlSource&lt;T&gt;'s columns
    /// are T's OData members); these tests don't reference OpenAutoMapper.OData.
    /// </summary>
    public const string ODataAttributes = """
        namespace OpenAutoMapper.OData
        {
            [System.AttributeUsage(System.AttributeTargets.Class)] public sealed class ODataEntityAttribute : System.Attribute { }
            [System.AttributeUsage(System.AttributeTargets.Property)] public sealed class ODataIgnoreAttribute : System.Attribute { }
        }
        """;

    private static readonly Lazy<List<MetadataReference>> _references = new(() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToList());

    public static GeneratorRun Run(params string[] sources) => Run(sources, extraReferences: []);

    public static GeneratorRun Run(string[] sources, MetadataReference[] extraReferences, NullableContextOptions nullable = NullableContextOptions.Enable)
    {
        var compilation = CreateCompilation(sources, extraReferences, nullable: nullable);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new SqlServerGenerator().AsSourceGenerator()],
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        var all = output.GetDiagnostics();
        var errors = all.Where(d => d.Severity == DiagnosticSeverity.Error).ToImmutableArray();
        var warnings = all.Where(d => d.Severity == DiagnosticSeverity.Warning && d.Location.SourceTree?.FilePath.EndsWith(".g.cs", StringComparison.Ordinal) == true).ToImmutableArray();
        var generated = driver.GetRunResult().GeneratedTrees.Select(t => t.ToString()).ToArray();
        return new GeneratorRun(diagnostics, errors, warnings, generated, driver, compilation, output);
    }

    public static CSharpCompilation CreateCompilation(string[] sources, MetadataReference[] extraReferences, string assemblyName = "Consumer", NullableContextOptions nullable = NullableContextOptions.Enable) =>
        CSharpCompilation.Create(
            assemblyName,
            sources.Select((s, i) => CSharpSyntaxTree.ParseText(s, new CSharpParseOptions(LanguageVersion.Latest), path: $"Source{i}.cs")),
            _references.Value.Concat(extraReferences),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: nullable));

    public static IEnumerable<string> Ids(this GeneratorRun run) => run.GeneratorDiagnostics.Select(d => d.Id);
}
