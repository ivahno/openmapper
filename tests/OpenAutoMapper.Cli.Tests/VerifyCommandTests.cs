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

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a file may still be held on Windows.
        }
    }

    [Fact]
    public void A_built_assembly_and_its_referenced_metadata_are_read_from_the_files()
    {
        var app = BuildModelsAndApp();

        var target = VerifyCommand.Collect(new BuildOutput(app, null));

        target.Notes.Should().ContainSingle().Which.Should().Contain("without a build, every assembly in");
        target.Queries.Select(q => q.Name).Should().Equal("Shop.App.Queries.CountAsync", "Shop.App.Queries.SkuAsync");
        var sku = target.Queries.Single(q => q.Name.EndsWith("SkuAsync", StringComparison.Ordinal));
        sku.Returns.Should().Be("scalar");
        sku.Parameters.Should().Equal(new RegisteredParameter("@id", "int", false, false));
        sku.Columns.Should().Equal(new RegisteredColumn("Sku", "varchar(20)", "String?", "not null"));
        target.Tables.Select(t => (t.Table.Name, t.Assembly)).Should().Equal(("dbo.Item", "App.dll"), ("dbo.Item", "Models.dll"));
        target.Duplicates.Should().ContainSingle().Which.Should().Contain("dbo.Item.Sku is declared 2 times (App.dll, Models.dll)");
    }

    [Fact]
    public void Queries_in_a_referenced_project_are_read_for_the_host()
    {
        var data = Emit("Data", [], """
            using System.Threading;
            using System.Threading.Tasks;
            using OpenAutoMapper.Sql;

            [assembly: SqlMetadata]
            [assembly: SqlColumn("dbo", "Item", "ItemId", "int", IsKey = true)]

            namespace Shop.Data;

            public static partial class Queries
            {
                [Sql("SELECT COUNT(*) FROM dbo.Item;")]
                public static partial Task<int> CountAsync(ISqlSession session, CancellationToken ct);
            }
            """);
        var web = Emit("Web", [MetadataReference.CreateFromFile(data)], "public static class Startup { public static object Use() => typeof(Shop.Data.Queries); }");

        var target = VerifyCommand.Collect(new BuildOutput(web, [data]));

        target.Queries.Select(q => q.Name).Should().Equal("Shop.Data.Queries.CountAsync");
        target.Tables.Should().ContainSingle().Which.Assembly.Should().Be("Data.dll");
        target.Notes.Should().BeEmpty();
    }

    // ADR 0004 D3: a [Sql] method returning SqlSource<T> registers its query as a row result, so oam sql verify (and, for
    // PostgreSQL, oam sql prepare) check its columns by name like any other.
    [Fact]
    public void A_source_is_registered_as_rows_and_found()
    {
        var app = Emit("Sources", [], """
            using System.Collections.Generic;
            using OpenAutoMapper.Sql;
            using OpenAutoMapper.Sql.SqlServer;

            [assembly: SqlMetadata]
            [assembly: SqlColumn("dbo", "Item", "ItemId", "int", IsKey = true)]
            [assembly: SqlColumn("dbo", "Item", "Sku", "varchar(20)")]
            [assembly: SqlColumn("dbo", "Item", "Owner", "int")]

            namespace Shop.Data
            {
                // Related is a navigation (an [ODataEntity] type, matched by name), so it binds to no column.
                [OpenAutoMapper.OData.ODataEntity]
                public sealed record ItemDto(int ItemId, string Sku, List<ItemDto> Related);

                public static partial class Sources
                {
                    [Sql("SELECT ItemId, Sku FROM dbo.Item WHERE Owner = @owner;")]
                    public static partial SqlSource<ItemDto> Items(SqlServerSession session, int owner);
                }
            }

            namespace OpenAutoMapper.OData
            {
                public sealed class ODataEntityAttribute : System.Attribute { }
            }
            """);

        var query = VerifyCommand.Collect(new BuildOutput(app, [])).Queries.Should().ContainSingle().Subject;

        query.Name.Should().Be("Shop.Data.Sources.Items");
        query.Returns.Should().Be("rows");
        query.Parameters.Should().Equal(new RegisteredParameter("@owner", "int", false, false));
        query.Columns.Should().Equal(new RegisteredColumn("ItemId", "int", "Int32", "not null"), new RegisteredColumn("Sku", "varchar(20)", "String", "not null"));
    }

    [Fact]
    public void With_the_builds_references_an_unrelated_metadata_assembly_beside_it_is_not_read()
    {
        var app = BuildModelsAndApp();
        Emit("Stale", [], """
            using OpenAutoMapper.Sql;
            [assembly: SqlMetadata]
            [assembly: SqlColumn("dbo", "Item", "Sku", "varchar(99)")]
            """);
        var models = Path.Combine(_directory, "Models.dll");

        var fromBuild = VerifyCommand.Collect(new BuildOutput(app, [models]));
        var fromFolder = VerifyCommand.Collect(new BuildOutput(app, null));

        fromBuild.Tables.Select(t => t.Assembly).Should().Equal("App.dll", "Models.dll");
        fromFolder.Tables.Select(t => t.Assembly).Should().Equal("App.dll", "Models.dll", "Stale.dll");
        fromFolder.Duplicates.Should().ContainSingle().Which.Should().Contain("3 times");
    }

    [Fact]
    public async Task An_assembly_without_a_registry_fails_before_connecting()
    {
        var services = new CliServices
        {
            Environment = _ => "Server=nowhere;Password=dummy-secret",
            OpenSession = (_, _, _) => throw new InvalidOperationException("must not connect"),
        };

        var (exit, output) = await RedactionTests.Run(["sql", "verify", "--assembly", typeof(VerifyCommandTests).Assembly.Location, "--connection-env", "UNUSED"], services);

        exit.Should().Be(2);
        output.Should().Contain("register no queries and declare no table metadata").And.Contain("oam doctor").And.NotContain("must not connect").And.NotContain("dummy-secret");
    }

    [Fact]
    public async Task A_missing_connection_fails_before_building()
    {
        var services = new CliServices
        {
            Environment = _ => null,
            RunProcess = (_, _, _, _) => throw new InvalidOperationException("must not build"),
        };

        var (exit, output) = await RedactionTests.Run(["sql", "verify", "--project", _directory, "--connection-env", "OAM_MISSING"], services);

        exit.Should().Be(2);
        output.Should().Contain("The environment variable OAM_MISSING is not set").And.NotContain("must not build");
    }

    [Theory]
    [InlineData(false, "build", "-t:Build", "-c", "Release", "-f", "net10.0", "-getItem:ReferencePath")]
    [InlineData(true, "msbuild", "-p:Configuration=Release", "-p:TargetFramework=net10.0")]
    public async Task The_project_is_built_unless_told_not_to_and_its_TargetPath_and_references_are_read(bool noBuild, params string[] expected)
    {
        var app = BuildModelsAndApp();
        var models = Path.Combine(_directory, "Models.dll");
        var project = Path.Combine(_directory, "App.csproj");
        File.WriteAllText(project, "<Project />");
        IReadOnlyList<string>? seen = null;
        static string Json(string path) => path.Replace("\\", "\\\\", StringComparison.Ordinal);
        ProcessRunner run = (_, args, _, _) =>
        {
            seen = args;
            return Task.FromResult(new ProcessResult(0, $$$"""{"Properties":{"TargetPath":"{{{Json(app)}}}","TargetFramework":"net10.0"},"Items":{"ReferencePath":[{"Identity":"x","FullPath":"{{{Json(models)}}}"}]}}""", ""));
        };

        var output = await VerifyCommand.AssemblyPathAsync(new VerifyOptions(_directory, "net10.0", "Release", noBuild, null, false, false), run, CancellationToken.None);

        output.Path.Should().Be(app);
        seen.Should().ContainInOrder(expected).And.Contain("-getProperty:TargetPath").And.Contain(project);
        if (noBuild)
        {
            output.References.Should().BeNull("without a build there is no ReferencePath; the folder is read");
        }
        else
        {
            output.References.Should().Equal(models);
        }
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
