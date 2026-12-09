using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace OpenAutoMapper.OData.Generator.Tests;

internal sealed record GeneratorRun(
    ImmutableArray<Diagnostic> GeneratorDiagnostics,
    ImmutableArray<Diagnostic> CompilationErrors,
    ImmutableArray<Diagnostic> GeneratedCodeWarnings,
    string[] GeneratedSources,
    GeneratorDriver Driver,
    CSharpCompilation Input,
    Compilation Output);

/// <summary>Runs the OData generator in-process and compiles its output against the real OpenAutoMapper.OData.</summary>
internal static class GeneratorHarness
{
    public const string Usings = """
        using System;
        using System.Collections.Generic;
        using System.ComponentModel.DataAnnotations;
        using System.Text.Json.Serialization;
        using OpenAutoMapper.OData;
        """;

    private static readonly Lazy<List<MetadataReference>> _references = new(() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToList());

    public static GeneratorRun Run(params string[] sources) => Run(sources, extraReferences: []);

    public static GeneratorRun Run(string[] sources, MetadataReference[] extraReferences, LanguageVersion languageVersion = LanguageVersion.CSharp11, string assemblyName = "Consumer")
    {
        var compilation = CSharpCompilation.Create(
            assemblyName,
            sources.Select((s, i) => CSharpSyntaxTree.ParseText(s, new CSharpParseOptions(languageVersion), path: $"Source{i}.cs")),
            _references.Value.Concat(extraReferences),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new ODataGenerator().AsSourceGenerator()],
            parseOptions: new CSharpParseOptions(languageVersion),
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        var all = output.GetDiagnostics();
        var errors = all.Where(d => d.Severity == DiagnosticSeverity.Error).ToImmutableArray();
        var warnings = all.Where(d => d.Severity == DiagnosticSeverity.Warning && d.Location.SourceTree?.FilePath.EndsWith(".g.cs", StringComparison.Ordinal) == true).ToImmutableArray();
        var generated = driver.GetRunResult().GeneratedTrees.Select(t => t.ToString()).ToArray();
        return new GeneratorRun(diagnostics, errors, warnings, generated, driver, compilation, output);
    }

    public static IEnumerable<string> Ids(this GeneratorRun run) => run.GeneratorDiagnostics.Select(d => d.Id);

    /// <summary>The generated file of a type (by its simple name).</summary>
    public static string Source(this GeneratorRun run, string typeName) =>
        run.GeneratedSources.Single(s => s.Contains($" {typeName} : global::OpenAutoMapper.OData.IODataEntity<", StringComparison.Ordinal));

    /// <summary>Emits the output compilation to an image.</summary>
    public static byte[] Emit(this GeneratorRun run)
    {
        using var stream = new MemoryStream();
        var result = run.Output.Emit(stream);
        if (!result.Success)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, result.Diagnostics));
        }

        return stream.ToArray();
    }

    /// <summary>The member table a compiled view model's generated code returns (<c>ODataEntityType.Of&lt;T&gt;()</c>).</summary>
    public static ODataEntityType EntityTypeOf(Type type) =>
        (ODataEntityType)typeof(ODataEntityType).GetMethod(nameof(ODataEntityType.Of))!.MakeGenericMethod(type).Invoke(null, null)!;

    /// <summary>Loads compiled images into one load context, so they resolve each other; everything else comes from the test's.</summary>
    public static Assembly[] Load(params byte[][] images)
    {
        var context = new ImageLoadContext();
        return images.Select(i => context.LoadFromStream(new MemoryStream(i))).ToArray();
    }

    private sealed class ImageLoadContext() : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName assemblyName) =>
            Assemblies.FirstOrDefault(a => a.GetName().Name == assemblyName.Name);
    }
}
