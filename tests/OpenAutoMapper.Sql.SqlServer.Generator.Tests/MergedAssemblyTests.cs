using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace OpenAutoMapper.Sql.SqlServer.Generator.Tests;

/// <summary>
/// The shipped generator is the ILRepack output with ScriptDom internalized (ADR 0001 D2). Load that
/// file alone, in its own load context, and run it: parse errors need ScriptDom's resources too.
/// </summary>
public sealed class MergedAssemblyTests
{
    private static readonly string _path = typeof(MergedAssemblyTests).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(a => a.Key == "MergedGenerator").Value!;

    [Fact]
    public void The_merged_generator_references_no_ScriptDom_assembly()
    {
        File.Exists(_path).Should().BeTrue(_path);
        var references = ReferencedAssemblies(_path);

        references.Should().NotContain(r => r.StartsWith("Microsoft.SqlServer", StringComparison.Ordinal));
        references.Should().Contain("Microsoft.CodeAnalysis");
    }

    [Fact]
    public void The_merged_generator_runs_on_its_own_and_reports_parse_errors_with_their_messages()
    {
        var context = new AssemblyLoadContext("merged-generator", isCollectible: true);
        try
        {
            // Roslyn resolves from the default context (as in a compiler host); nothing else may be needed.
            var assembly = context.LoadFromAssemblyPath(_path);
            var generator = (IIncrementalGenerator)Activator.CreateInstance(assembly.GetType("OpenAutoMapper.Sql.SqlServer.Generator.SqlServerGenerator", throwOnError: true)!)!;

            var source = GeneratorHarness.Usings + """

                namespace Probe;

                public static partial class Q
                {
                    [Sql("SELEC ItemId FROM dbo.Item;")]
                    public static partial Task<IReadOnlyList<int>> Broken(ISqlSession s, CancellationToken ct);

                    [Sql("SELECT ItemId FROM dbo.Item WHERE Sku = @sku;")]
                    public static partial Task<IReadOnlyList<int>> Fine(ISqlSession s, string sku, CancellationToken ct);
                }
                """;
            var compilation = GeneratorHarness.CreateCompilation([GeneratorHarness.Metadata, source], []);
            CSharpGeneratorDriver.Create(generator).RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);

            var parseError = diagnostics.Should().ContainSingle().Which;
            parseError.Id.Should().Be("OMSQL001");
            parseError.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Should().Contain("Incorrect syntax near");
            output.SyntaxTrees.Should().Contain(t => t.ToString().Contains("SizeFor(sku, 20, -1)", StringComparison.Ordinal));
            context.Assemblies.Select(a => a.GetName().Name).Should().NotContain(n => n!.StartsWith("Microsoft.SqlServer", StringComparison.Ordinal));
        }
        finally
        {
            context.Unload();
        }
    }

    private static string[] ReferencedAssemblies(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new System.Reflection.PortableExecutable.PEReader(stream);
        var metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(reader);
        return metadata.AssemblyReferences.Select(h => metadata.GetString(metadata.GetAssemblyReference(h).Name)).ToArray();
    }
}
