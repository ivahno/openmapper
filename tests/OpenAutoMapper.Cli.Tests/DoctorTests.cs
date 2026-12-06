using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using OpenAutoMapper.Cli.Commands;
using OpenAutoMapper.Cli.Scaffold;
using Xunit;

namespace OpenAutoMapper.Cli.Tests;

public sealed class DoctorTests
{
    private static readonly MetadataFiles _noMetadata = new([], [], [], 0);
    private static readonly IReadOnlyList<string> _merged = ["System.Runtime", "Microsoft.CodeAnalysis"];

    [Fact]
    public void A_healthy_project_has_only_ok_lines()
    {
        var findings = DoctorCommand.Diagnose(
            ["/p/OpenAutoMapper.Generator.dll", "/p/OpenAutoMapper.Sql.SqlServer.Generator.dll", "/sdk/Microsoft.CodeAnalysis.NetAnalyzers.dll"],
            new Dictionary<string, string> { ["OpenAutoMapper"] = "1.1.0", ["OpenAutoMapper.Sql.SqlServer"] = "1.1.0", ["Other"] = "2.0.0" },
            _noMetadata,
            _ => _merged);

        findings.Should().OnlyContain(f => f.StartsWith("ok:", StringComparison.Ordinal)).And.HaveCount(4);
    }

    [Fact]
    public void Each_problem_is_named()
    {
        var findings = DoctorCommand.Diagnose(
            ["/a/OpenAutoMapper.Sql.SqlServer.Generator.dll", "/b/OpenAutoMapper.Sql.SqlServer.Generator.dll"],
            new Dictionary<string, string> { ["OpenAutoMapper"] = "1.1.0", ["OpenAutoMapper.Sql"] = "1.0.2" },
            new MetadataFiles([], [], ["dbo.T.Id is declared 2 times: A.cs(1), B.cs(1)"], 2),
            _ => _merged);

        findings.Where(f => f.StartsWith("problem:", StringComparison.Ordinal)).Should().HaveCount(5);
        findings.Should().Contain(f => f.Contains("OpenAutoMapper.Sql.SqlServer.Generator.dll is an analyzer 2 times", StringComparison.Ordinal));
        findings.Should().Contain(f => f.Contains("OpenAutoMapper is referenced but OpenAutoMapper.Generator.dll is not an analyzer", StringComparison.Ordinal));
        findings.Should().Contain(f => f.Contains("differ in version", StringComparison.Ordinal));
        findings.Should().Contain(f => f.Contains("declared 2 times", StringComparison.Ordinal));
        findings.Should().Contain(f => f.Contains("[assembly: SqlMetadata] appears 2 times", StringComparison.Ordinal));
    }

    [Fact]
    public void An_unmerged_SQL_generator_is_a_problem()
    {
        var findings = DoctorCommand.Diagnose(["/x/OpenAutoMapper.Sql.SqlServer.Generator.dll"], new Dictionary<string, string>(), _noMetadata, _ => ["Microsoft.SqlServer.TransactSql.ScriptDom"]);

        findings.Should().Contain(f => f.StartsWith("problem:", StringComparison.Ordinal) && f.Contains("not the merged SQL generator", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_build_that_prints_more_than_the_analyzer_list_is_an_error_not_a_crash()
    {
        var directory = Directory.CreateTempSubdirectory("oam-doctor-").FullName;
        File.WriteAllText(Path.Combine(directory, "App.csproj"), "<Project />");
        IReadOnlyList<string>? build = null;
        var services = new CliServices
        {
            RunProcess = (_, args, _, _) =>
            {
                if (!args.Contains("msbuild"))
                {
                    build = args;
                }

                return Task.FromResult(new ProcessResult(0, args.Contains("msbuild") ? """{"Properties":{"TargetFramework":"net10.0","TargetFrameworks":""}}""" : "Build succeeded.\nnot json", ""));
            },
        };

        try
        {
            var (exit, output) = await RedactionTests.Run(["doctor", "--project", directory], services);

            exit.Should().Be(2);
            output.Should().Contain("the build printed something other than the analyzer list").And.Contain("not json");
            build.Should().Contain("-t:Build", "without a named target -getItem reports evaluation items only, missing package analyzers");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task A_real_project_with_the_SQL_generator_twice_is_diagnosed_from_its_build()
    {
        var merged = typeof(DoctorTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "MergedGenerator").Value!;
        var directory = Directory.CreateTempSubdirectory("oam-doctor-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(directory, "Consumer.csproj"), $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFrameworks>{string.Join(";", new[] { "net8.0", TargetFramework }.Distinct())}</TargetFrameworks></PropertyGroup>
                  <ItemGroup>
                    <Analyzer Include="{merged}" />
                    <Analyzer Include="{merged}" />
                  </ItemGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(directory, "Class1.cs"), "public static class Class1 { }");

            var (exit, output) = await RedactionTests.Run(["doctor", "--project", directory, "--framework", TargetFramework]);

            output.Should().Contain($"Consumer.csproj ({TargetFramework})").And.Contain("OpenAutoMapper.Sql.SqlServer.Generator.dll is an analyzer 2 times");
            exit.Should().Be(1, output);
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                // Best effort: a build process may still hold a file on Windows.
            }
        }
    }

    private static string TargetFramework => "net" + Environment.Version.ToString(2);
}
