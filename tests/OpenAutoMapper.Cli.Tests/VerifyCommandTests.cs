using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using OpenAutoMapper.Cli.Commands;
using OpenAutoMapper.Sql.Schema;
using OpenAutoMapper.Sql.SqlServer.Generator;
using Xunit;

namespace OpenAutoMapper.Cli.Tests;

/// <summary>oam sql verify without a database: reading built assemblies, finding them, failing early.</summary>
public sealed class VerifyCommandTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("oam-verify-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void A_built_assembly_and_its_referenced_metadata_are_read_from_the_files()
    {
        var app = BuildModelsAndApp();

        var target = VerifyCommand.Collect(app);

        target.Queries.Select(q => q.Name).Should().Equal("Shop.App.Queries.CountAsync", "Shop.App.Queries.SkuAsync");
        var sku = target.Queries.Single(q => q.Name.EndsWith("SkuAsync", StringComparison.Ordinal));
        sku.Returns.Should().Be("scalar");
        sku.Parameters.Should().Equal(new RegisteredParameter("@id", "int", false, false));
        sku.Columns.Should().Equal(new RegisteredColumn("Sku", "varchar(20)", "String?", "not null"));
        target.Tables.Select(t => (t.Table.Name, t.Assembly)).Should().Equal(("dbo.Item", "App.dll"), ("dbo.Item", "Models.dll"));
        target.Duplicates.Should().ContainSingle().Which.Should().Contain("dbo.Item.Sku is declared 2 times (App.dll, Models.dll)");
    }

    [Fact]
    public async Task An_assembly_without_a_registry_fails_before_connecting()
    {
        var services = new CliServices { OpenSession = (_, _) => throw new InvalidOperationException("must not connect") };

        var (exit, output) = await RedactionTests.Run(["sql", "verify", "--assembly", typeof(VerifyCommandTests).Assembly.Location, "--connection-env", "UNUSED"], services);

        exit.Should().Be(2);
        output.Should().Contain("registers no queries and declares no table metadata").And.Contain("oam doctor").And.NotContain("must not connect");
    }

    [Theory]
    [InlineData(false, "build", "-c", "Release", "-f", "net10.0")]
    [InlineData(true, "msbuild", "-p:Configuration=Release", "-p:TargetFramework=net10.0")]
    public async Task The_project_is_built_unless_told_not_to_and_its_TargetPath_is_read(bool noBuild, params string[] expected)
    {
        var app = BuildModelsAndApp();
        var project = Path.Combine(_directory, "App.csproj");
        File.WriteAllText(project, "<Project />");
        IReadOnlyList<string>? seen = null;
        ProcessRunner run = (_, args, _, _) =>
        {
            seen = args;
            return Task.FromResult(new ProcessResult(0, $$$"""{"Properties":{"TargetPath":"{{{app.Replace("\\", "\\\\", StringComparison.Ordinal)}}}"}}""", ""));
        };

        var path = await VerifyCommand.AssemblyPathAsync(new VerifyOptions(_directory, "net10.0", "Release", noBuild, null, false, false), run, CancellationToken.None);

        path.Should().Be(app);
        seen.Should().ContainInOrder(expected).And.Contain("-getProperty:TargetPath").And.Contain(project);
    }

    [Fact]
    public async Task A_missing_build_output_with_no_build_says_to_build()
    {
        File.WriteAllText(Path.Combine(_directory, "App.csproj"), "<Project />");
        ProcessRunner run = (_, _, _, _) => Task.FromResult(new ProcessResult(0, """{"Properties":{"TargetPath":"/nowhere/App.dll"}}""", ""));

        var find = () => VerifyCommand.AssemblyPathAsync(new VerifyOptions(_directory, "net10.0", "Debug", true, null, false, false), run, CancellationToken.None);

        (await find.Should().ThrowAsync<Infrastructure.CliException>()).Which.Message.Should().Contain("build the project first");
    }

    /// <summary>Models.dll: [SqlMetadata] + Item; App.dll references it, has queries and re-declares one column.</summary>
    private string BuildModelsAndApp()
    {
        var models = Emit("Models", [], """
            using OpenAutoMapper.Sql;
            [assembly: SqlMetadata]
            [assembly: SqlColumn("dbo", "Item", "ItemId", "int", IsKey = true)]
            [assembly: SqlColumn("dbo", "Item", "Sku", "varchar(20)")]
            """);
        return Emit("App", [MetadataReference.CreateFromFile(models)], """
            using System.Threading;
            using System.Threading.Tasks;
            using OpenAutoMapper.Sql;

            [assembly: SqlColumn("dbo", "Item", "Sku", "varchar(20)")]

            namespace Shop.App;

            public static partial class Queries
            {
                [Sql("SELECT Sku FROM dbo.Item WHERE ItemId = @id;")]
                public static partial Task<string?> SkuAsync(ISqlSession session, int id, CancellationToken ct);

                [Sql("SELECT COUNT(*) FROM dbo.Item;")]
                public static partial Task<int> CountAsync(ISqlSession session, CancellationToken ct);
            }
            """);
    }

    private string Emit(string name, MetadataReference[] references, string source)
    {
        var compilation = CSharpCompilation.Create(
            name,
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest))],
            ScaffoldWriterTests._references.Value.Concat(references),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        CSharpGeneratorDriver.Create(new SqlServerGenerator()).RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        diagnostics.Should().BeEmpty();
        var path = Path.Combine(_directory, name + ".dll");
        var result = output.Emit(path);
        result.Success.Should().BeTrue(string.Join("\n", result.Diagnostics));
        return path;
    }
}
