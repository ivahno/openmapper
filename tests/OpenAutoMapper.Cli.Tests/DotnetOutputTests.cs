using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using OpenAutoMapper.Cli.Commands;
using OpenAutoMapper.Cli.Infrastructure;
using Xunit;

namespace OpenAutoMapper.Cli.Tests;

/// <summary>
/// What `dotnet build -getItem/-getProperty` prints in a real project: the implicit restore's NuGet audit warnings come
/// before the JSON (found on a downstream application in OM8; the smoke consumers had no warnings).
/// </summary>
public sealed class DotnetOutputTests
{
    private const string Json = """
        {
          "Properties": {
            "ProjectAssetsFile": "/src/App/obj/project.assets.json"
          },
          "Items": {
            "Analyzer": [
              { "Identity": "/nuget/openautomapper/analyzers/dotnet/cs/OpenAutoMapper.Generator.dll", "FullPath": "/nuget/openautomapper/analyzers/dotnet/cs/OpenAutoMapper.Generator.dll" }
            ]
          }
        }
        """;

    private const string Warnings =
        "/src/App/App.csproj : warning NU1903: Package 'Some.Package' 1.0.0 has a known high severity vulnerability, https://example.org/advisory\n" +
        "/src/App/App.csproj : warning NU1902: Package 'Other.Package' 2.0.0 has a known moderate severity vulnerability {details}\n";

    [Theory]
    [InlineData("")]
    [InlineData(Warnings)]
    public void The_JSON_is_found_after_restore_warnings(string before)
    {
        var (analyzers, assets) = DoctorCommand.ParseBuild(before + Json + "\n");

        analyzers.Should().Equal("/nuget/openautomapper/analyzers/dotnet/cs/OpenAutoMapper.Generator.dll");
        assets.Should().Be("/src/App/obj/project.assets.json");
    }

    [Fact]
    public void Lines_after_the_JSON_and_a_line_that_only_starts_like_it_are_ignored()
    {
        using var document = Dotnet.ParseJson("{ not json, a warning that starts with a brace\n" + Json.Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\nBuild succeeded.\r\n");

        document.RootElement.GetProperty("Properties").GetProperty("ProjectAssetsFile").GetString().Should().Be("/src/App/obj/project.assets.json");
    }

    [Fact]
    public async Task A_single_property_printed_after_warnings_is_the_last_line()
    {
        ProcessRunner run = (_, _, _, _) => Task.FromResult(new ProcessResult(0, Warnings + "net10.0\n", ""));

        var properties = await Dotnet.PropertiesAsync(run, ["msbuild", "App.csproj", "-getProperty:TargetFramework"], "App.csproj", "read", CancellationToken.None);

        properties["TargetFramework"].Should().Be("net10.0");
    }

    [Fact]
    public async Task Several_properties_printed_after_warnings_are_read()
    {
        ProcessRunner run = (_, _, _, _) => Task.FromResult(new ProcessResult(0, Warnings + """{ "Properties": { "TargetFramework": "", "TargetFrameworks": "net8.0;net10.0" } }""", ""));

        var framework = await Dotnet.FrameworkAsync("App.csproj", run, CancellationToken.None);

        framework.Should().Be("net8.0");
    }

    [Fact]
    public void An_unrelated_json_object_before_msbuild_output_is_ignored()
    {
        using var document = Dotnet.ParseJson("{\"unrelated\": true}\n" + Json + "\n");

        document.RootElement.GetProperty("Properties").GetProperty("ProjectAssetsFile").GetString().Should().Be("/src/App/obj/project.assets.json");
    }

    [Fact]
    public async Task RunForResult_reads_clean_json_from_getResultOutputFile_when_written()
    {
        ProcessRunner run = (_, arguments, _, _) =>
        {
            var flag = arguments.Single(a => a.StartsWith("-getResultOutputFile:", StringComparison.Ordinal));
            System.IO.File.WriteAllText(flag.Substring("-getResultOutputFile:".Length), Json);
            return Task.FromResult(new ProcessResult(0, "noisy stdout { not json }", ""));
        };

        var (_, output) = await Dotnet.RunForResultAsync(run, ["build", "App.csproj", "-getItem:Analyzer"], ".", CancellationToken.None);

        var (analyzers, assets) = DoctorCommand.ParseBuild(output);
        analyzers.Should().ContainSingle();
        assets.Should().Be("/src/App/obj/project.assets.json");
    }

    [Fact]
    public void Tail_normalizes_CRLF_line_endings()
    {
        var tailed = Dotnet.Tail("line 1\r\n\r\nline 2\r\n");

        tailed.Should().Be("line 1\nline 2");
    }
}
