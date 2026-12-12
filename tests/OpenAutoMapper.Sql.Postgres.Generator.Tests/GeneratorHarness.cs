using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace OpenAutoMapper.Sql.Postgres.Generator.Tests;

internal sealed record GeneratorRun(
    ImmutableArray<Diagnostic> GeneratorDiagnostics,
    ImmutableArray<Diagnostic> CompilationErrors,
    string[] GeneratedSources,
    Compilation Output,
    Compilation Input,
    GeneratorDriver Driver);

internal static class GeneratorHarness
{
    public const string Usings = """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using OpenAutoMapper.Sql;
        using OpenAutoMapper.Sql.Postgres;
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

    // The test host's trusted assemblies include OpenAutoMapper.Sql, .Postgres, .SqlServer, Npgsql and SqlClient.
    private static readonly Lazy<List<MetadataReference>> _all = new(() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToList());

    /// <summary>References without the SQL Server provider, as a PostgreSQL-only consumer has them.</summary>
    private static readonly Lazy<List<MetadataReference>> _postgresOnly = new(() =>
        _all.Value.Where(r => !Path.GetFileName(r.Display!).StartsWith("OpenAutoMapper.Sql.SqlServer", StringComparison.Ordinal)).ToList());

    public static GeneratorRun Run(params string[] sources) => Run(sources, withSqlServer: false);

    public static GeneratorRun Run(string[] sources, bool withSqlServer, bool includeSqlServerGenerator = false, bool includePostgresGenerator = true, NullableContextOptions nullable = NullableContextOptions.Enable, IEnumerable<KeyValuePair<string, ReportDiagnostic>>? diagnosticOptions = null)
    {
        var compilation = CSharpCompilation.Create(
            "Consumer",
            sources.Select((s, i) => CSharpSyntaxTree.ParseText(s, new CSharpParseOptions(LanguageVersion.Latest), path: $"Source{i}.cs")),
            withSqlServer ? _all.Value : _postgresOnly.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: nullable, specificDiagnosticOptions: diagnosticOptions));
        var generators = new List<ISourceGenerator>();
        if (includePostgresGenerator)
        {
            generators.Add(new PostgresGenerator().AsSourceGenerator());
        }

        if (includeSqlServerGenerator)
        {
            generators.Add(new OpenAutoMapper.Sql.SqlServer.Generator.SqlServerGenerator().AsSourceGenerator());
        }

        // What the packages' targets set from the compiler's analyzer list: which SQL generators run (ADR 0003 D5).
        var properties = new Dictionary<string, string>();
        if (includeSqlServerGenerator)
        {
            properties["build_property.OamSqlServerGenerator"] = "true";
        }

        if (includePostgresGenerator)
        {
            properties["build_property.OamSqlPostgresGenerator"] = "true";
        }

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators,
            optionsProvider: new Options(properties),
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        var errors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToImmutableArray();
        var generated = driver.GetRunResult().GeneratedTrees.Select(t => t.ToString()).ToArray();
        return new GeneratorRun(diagnostics, errors, generated, output, compilation, driver);
    }

    public static IEnumerable<string> Ids(this GeneratorRun run) => run.GeneratorDiagnostics.Select(d => d.Id);

    /// <summary>A description of <paramref name="name"/> with the key the generator expects for its SQL and parameters.</summary>
    public static string Describe(string name, string sql, (string Name, string Type)[] parameters, params (string Name, string Type, string Nullability)[] columns) =>
        $"[assembly: SqlDescribed(\"{name}\", \"{PostgresEmitter.DescriptionKey(sql, parameters.Select(p => p.Name + ":" + p.Type))}\", " +
        $"ColumnNames = new string[] {{ {string.Join(", ", columns.Select(c => "\"" + c.Name + "\""))} }}, " +
        $"ColumnTypes = new string[] {{ {string.Join(", ", columns.Select(c => "\"" + c.Type + "\""))} }}, " +
        $"ColumnNullability = new string[] {{ {string.Join(", ", columns.Select(c => "\"" + c.Nullability + "\""))} }})]";
}

internal sealed class Options(Dictionary<string, string> global) : AnalyzerConfigOptionsProvider
{
    public override AnalyzerConfigOptions GlobalOptions { get; } = new Values(global);

    public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => Values.Empty;

    public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => Values.Empty;

    private sealed class Values(Dictionary<string, string> values) : AnalyzerConfigOptions
    {
        public static readonly Values Empty = new([]);

        public override bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value) => values.TryGetValue(key, out value);
    }
}
