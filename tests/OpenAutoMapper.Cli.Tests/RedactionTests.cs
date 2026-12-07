using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using OpenAutoMapper.Cli.Infrastructure;
using Xunit;

namespace OpenAutoMapper.Cli.Tests;

/// <summary>Connection strings and passwords never reach the output, whatever path writes it.</summary>
public sealed class RedactionTests
{
    private const string Password = "Sup3rS3cret!";
    private const string Connection = "Server=db.example;User Id=app;Password=" + Password + ";TrustServerCertificate=true";

    [Fact]
    public async Task A_split_connection_string_in_a_parse_error_is_masked()
    {
        var (exit, output) = await Run(["sql", "scaffold", "Server=db.example", "Password=" + Password]);

        exit.Should().Be(2);
        output.Should().Contain("Unrecognized").And.NotContain(Password);
    }

    [Fact]
    public async Task A_failed_connection_prints_neither_the_string_nor_the_password()
    {
        var services = new CliServices
        {
            // A driver message that echoes the connection string, the worst case.
            OpenSession = (cs, _, _) => throw new InvalidOperationException("could not open " + cs),
        };

        var (exit, output) = await Run(["sql", "scaffold", "--connection", Connection], services);

        exit.Should().Be(2);
        output.Should().Contain("could not open ***").And.NotContain(Password).And.NotContain("db.example;User Id");
        output.Should().Contain("warning: --connection puts the connection string in your shell history");
    }

    [Fact]
    public async Task A_connection_string_from_the_environment_is_masked_too()
    {
        var services = new CliServices
        {
            Environment = name => name == "OAM_DB" ? Connection : null,
            OpenSession = (cs, _, _) => throw new InvalidOperationException($"bad: {cs} / password={Password}"),
        };

        var (_, output) = await Run(["sql", "scaffold", "--connection-env", "OAM_DB"], services);

        output.Should().NotContain(Password).And.NotContain(Connection);
    }

    [Fact]
    public void A_line_split_across_writes_is_masked_whole()
    {
        var redactor = new Redactor();
        redactor.AddConnectionString(Connection);
        var sink = new StringWriter();
        using (var writer = new RedactingWriter(sink, redactor))
        {
            writer.Write("pass: Sup3r");
            writer.Write("S3cret!\nnext ");
            writer.Write("Pwd = other;x");
        }

        sink.ToString().Should().Be("pass: ***\nnext Pwd=***;x");
    }

    [Theory]
    [InlineData("-c=Server=db.example;User Id=app;Password=ShortFlagSecret!")]
    [InlineData("-c:Server=db.example;User Id=app;Password=ShortFlagSecret!")]
    public void Short_connection_flag_forms_and_escaped_quote_passwords_are_redacted(string arg)
    {
        var redactor = new Redactor();
        redactor.AddArguments(["sql", "scaffold", arg]);

        redactor.Redact("failed for ShortFlagSecret!").Should().Be("failed for ***");
    }

    [Fact]
    public void Escaped_double_quote_password_is_redacted_completely()
    {
        const string secret = "pa\"ss;word";
        const string cs = "Server=db.example;User Id=app;Password=\"pa\"\"ss;word\";TrustServerCertificate=true";
        var redactor = new Redactor();
        redactor.AddConnectionString(cs);

        redactor.Redact($"raw={cs} plain={secret}").Should().NotContain("word").And.NotContain(secret);
    }

    internal static async Task<(int Exit, string Output)> Run(IReadOnlyList<string> args, CliServices? services = null)
    {
        var output = new StringWriter();
        var exit = await OamCli.RunAsync(args, output, output, services ?? new CliServices(), CancellationToken.None);
        return (exit, output.ToString());
    }
}

public sealed class ConnectionResolverTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("oam-conn-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void Project_configuration_later_sources_win_and_every_value_is_registered()
    {
        File.WriteAllText(Path.Combine(_directory, "App.csproj"), "<Project><PropertyGroup><UserSecretsId>abc-123</UserSecretsId></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(_directory, "appsettings.json"), """{ "ConnectionStrings": { "Db": "Server=a;Password=pw-one" } }""");
        File.WriteAllText(Path.Combine(_directory, "appsettings.Development.json"), """{ "ConnectionStrings": { "Db": "Server=b;Password=pw-two" } }""");
        var secrets = Path.Combine(_directory, "secrets", "abc-123");
        Directory.CreateDirectory(secrets);
        File.WriteAllText(Path.Combine(secrets, "secrets.json"), """{ "ConnectionStrings:Db": "Server=c;Password=pw-three" }""");
        var redactor = new Redactor();

        var fromSecrets = ConnectionResolver.Resolve(new ConnectionOptions(null, _directory, "Db", null), redactor, TextWriter.Null, _ => null, Path.Combine(_directory, "secrets"));
        var fromEnvironment = ConnectionResolver.Resolve(new ConnectionOptions(null, _directory, "Db", null), redactor, TextWriter.Null, n => n == "ConnectionStrings__Db" ? "Server=d;Password=pw-four" : null, Path.Combine(_directory, "secrets"));

        fromSecrets.Should().Be("Server=c;Password=pw-three");
        fromEnvironment.Should().Be("Server=d;Password=pw-four");
        redactor.Redact("pw-one pw-two pw-three pw-four").Should().Be("*** *** *** ***");
    }

    [Theory]
    [InlineData(null, null, null, null, "Give the connection one way")]
    [InlineData("A", null, null, "x", "Give the connection one way")]
    [InlineData(null, ".", null, null, "--project and --connection-name go together")]
    [InlineData("MISSING", null, null, null, "The environment variable MISSING is not set")]
    public void Wrong_combinations_say_what_to_do(string? environment, string? project, string? name, string? explicitValue, string message)
    {
        var resolve = () => ConnectionResolver.Resolve(new ConnectionOptions(environment, project, name, explicitValue), new Redactor(), TextWriter.Null, _ => null);

        resolve.Should().Throw<CliException>().WithMessage(message + "*");
    }

    [Fact]
    public void A_missing_name_lists_where_it_looked()
    {
        File.WriteAllText(Path.Combine(_directory, "App.csproj"), "<Project />");

        var resolve = () => ConnectionResolver.Resolve(new ConnectionOptions(null, _directory, "Db", null), new Redactor(), TextWriter.Null, _ => null, _directory);

        resolve.Should().Throw<CliException>().WithMessage("No connection string 'Db' in App.csproj's appsettings, user secrets or ConnectionStrings__Db.");
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("nested/secret")]
    [InlineData(@"nested\secret")]
    public void UserSecretsId_with_path_traversal_is_rejected(string badId)
    {
        File.WriteAllText(Path.Combine(_directory, "App.csproj"), $"<Project><PropertyGroup><UserSecretsId>{badId}</UserSecretsId></PropertyGroup></Project>");

        var resolve = () => ConnectionResolver.Resolve(new ConnectionOptions(null, _directory, "Db", null), new Redactor(), TextWriter.Null, _ => null, _directory);

        resolve.Should().Throw<CliException>().WithMessage("Invalid UserSecretsId*");
    }
}

public sealed class ArgumentTests
{
    [Theory]
    [InlineData("sql scaffold --nullable maybe", "maybe")]
    [InlineData("sql proc-template --sql \"SELECT 1\" --procedure dbo.P", "Give either --procedure")]
    [InlineData("sql nope", "nope")]
    [InlineData("sql scaffold --metadata-only --procedure dbo.P", "--metadata-only writes table metadata only")]
    public async Task Bad_arguments_exit_2_with_a_message(string line, string echoed)
    {
        var args = System.CommandLine.Parsing.CommandLineParser.SplitCommandLine(line).ToArray();
        var services = new CliServices { OpenSession = (_, _, _) => throw new InvalidOperationException("must not connect") };

        var (exit, output) = await RedactionTests.Run(args, services);

        exit.Should().Be(2);
        output.Should().Contain("error:").And.Contain(echoed);
    }

    [Fact]
    public async Task Help_lists_the_commands()
    {
        var (exit, output) = await RedactionTests.Run(["sql", "--help"]);

        exit.Should().Be(0);
        output.Should().Contain("scaffold").And.Contain("proc-template");
    }
}
