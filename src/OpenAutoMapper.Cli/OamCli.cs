using System.CommandLine;
using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Npgsql;
using OpenAutoMapper.Cli.Commands;
using OpenAutoMapper.Cli.Infrastructure;
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Postgres;
using OpenAutoMapper.Sql.SqlServer;

namespace OpenAutoMapper.Cli;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };
        return await OamCli.RunAsync(args, Console.Out, Console.Error, new CliServices(), cancellation.Token).ConfigureAwait(false);
    }
}

/// <summary>The outside world, replaceable in tests.</summary>
internal sealed class CliServices
{
    public Func<string, string?> Environment { get; init; } = System.Environment.GetEnvironmentVariable;

    public string? UserSecretsRoot { get; init; }

    public Func<string, SqlProvider, CancellationToken, Task<OpenedSession>> OpenSession { get; init; } = OpenAsync;

    /// <summary>A session to use instead of a connection (tests: a transaction that is rolled back).</summary>
    public ISqlSession? Session { get; init; }

    public ProcessRunner RunProcess { get; init; } = RunAsync;

    private static async Task<OpenedSession> OpenAsync(string connectionString, SqlProvider provider, CancellationToken cancellationToken)
    {
        if (provider == SqlProvider.Postgres)
        {
            var postgres = new NpgsqlConnection(connectionString);
            try
            {
                await postgres.OpenAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await postgres.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            return new OpenedSession(new PostgresSession(postgres), postgres);
        }

        var connection = new SqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return new OpenedSession(new SqlServerSession(connection), connection);
    }

    private static async Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(fileName) { WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new CliException($"Could not start {fileName}.");
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return new ProcessResult(process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
    }
}

/// <summary>
/// The oam command line. Exit codes: 0 success, 1 a check found problems (or a stub was written), 2 an error.
/// Everything written goes through the redactor, including the parser's own messages, which echo arguments.
/// </summary>
internal static class OamCli
{
    public static async Task<int> RunAsync(IReadOnlyList<string> args, TextWriter output, TextWriter error, CliServices services, CancellationToken cancellationToken)
    {
        var redactor = new Redactor();
        redactor.AddArguments(args);
        using var @out = new RedactingWriter(output, redactor);
        using var err = new RedactingWriter(error, redactor);
        try
        {
            var root = Build(services, redactor, @out, err);

            // No response files: SQL parameters start with '@' ("--param \"@id int\"").
            var parse = root.Parse(args, new ParserConfiguration { ResponseFileTokenReplacer = null });
            if (parse.Errors.Count > 0)
            {
                foreach (var problem in parse.Errors)
                {
                    err.WriteLine("error: " + problem.Message);
                }

                err.WriteLine("Run oam --help for usage.");
                return 2;
            }

            return await parse.InvokeAsync(new InvocationConfiguration { Output = @out, Error = err, EnableDefaultExceptionHandler = false }, cancellationToken).ConfigureAwait(false);
        }
        catch (CliException exception)
        {
            err.WriteLine("error: " + exception.Message);
            return 2;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            err.WriteLine("Cancelled.");
            return 2;
        }
        catch (Exception exception)
        {
            err.WriteLine($"error: {exception.GetType().Name}: {exception.Message}");
            return 2;
        }
        finally
        {
            await @out.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            await err.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static RootCommand Build(CliServices services, Redactor redactor, TextWriter output, TextWriter error)
    {
        var connectionEnv = new Option<string>("--connection-env") { Description = "Environment variable holding the connection string (recommended)." };
        var project = new Option<string>("--project") { Description = "Project whose appsettings and user secrets hold the connection string (with --connection-name); for verify, also the project to check." };
        var connectionName = new Option<string>("--connection-name") { Description = "Name under ConnectionStrings in the project's configuration." };
        var connection = new Option<string>("--connection") { Description = "The connection string itself (discouraged: it ends up in shell history)." };
        var provider = new Option<string>("--provider") { Description = "sqlserver or postgres (default: from the project's queries, else from the connection string: Host= is PostgreSQL)." };
        provider.AcceptOnlyFromAmong("sqlserver", "postgres");

        Option<string> Namespace() => new("--namespace") { Description = "Namespace of the written types.", DefaultValueFactory = _ => "Data" };
        Option<string> OutputDirectory() => new("--output") { Description = "Directory to write to (and, with --verify-types, to read).", DefaultValueFactory = _ => "." };
        Option<bool> Records() => new("--records") { Description = "Write positional records instead of classes." };
        Option<string> Nullable()
        {
            var option = new Option<string>("--nullable") { Description = "Nullable reference annotations in written code: enable (default) or disable.", DefaultValueFactory = _ => "enable" };
            option.AcceptOnlyFromAmong("enable", "disable");
            return option;
        }

        Option<bool> Force() => new("--force") { Description = "Overwrite files that exist." };

        var schema = new Option<string[]>("--schema") { Description = "Only these schemas (repeat for several)." };
        var table = new Option<string[]>("--table") { Description = "Tables to scaffold, * and ? as wildcards (repeat for several)." };
        var view = new Option<string[]>("--view") { Description = "Views to scaffold (repeat for several)." };
        var procedure = new Option<string[]>("--procedure") { Description = "Procedures whose result types to scaffold (repeat for several)." };
        var metadataOnly = new Option<bool>("--metadata-only") { Description = "Write only the table metadata file, for projects that have their own types." };
        var metadataFile = new Option<string>("--metadata-file") { Description = "Name of the metadata file.", DefaultValueFactory = _ => "SqlMetadata.cs" };
        var verifyTypes = new Option<bool>("--verify-types") { Description = "Compare the metadata files under --output with the database instead of writing; exit 1 on a mismatch." };
        var (scaffoldNamespace, scaffoldOutput, scaffoldRecords, scaffoldNullable, scaffoldForce) = (Namespace(), OutputDirectory(), Records(), Nullable(), Force());
        var scaffold = new Command("scaffold", "Write C# table metadata ([assembly: SqlColumn]) and row types from the database.")
        {
            connectionEnv, project, connectionName, connection, provider, schema, table, view, procedure, scaffoldNamespace, scaffoldOutput, scaffoldRecords, scaffoldNullable, scaffoldForce, metadataOnly, metadataFile, verifyTypes,
        };
        scaffold.SetAction(async (parse, cancellationToken) =>
        {
            var options = new ScaffoldOptions(
                parse.GetValue(schema) ?? [], parse.GetValue(table) ?? [], parse.GetValue(view) ?? [], parse.GetValue(procedure) ?? [],
                parse.GetValue(scaffoldNamespace)!, parse.GetValue(scaffoldOutput)!, parse.GetValue(scaffoldRecords), parse.GetValue(scaffoldNullable) == "enable",
                parse.GetValue(scaffoldForce), parse.GetValue(metadataOnly), parse.GetValue(metadataFile)!, parse.GetValue(verifyTypes));
            ScaffoldCommand.Validate(options);
            await using var session = await OpenAsync(parse, cancellationToken).ConfigureAwait(false);
            return session.Session is PostgresSession postgres
                ? await PostgresScaffoldCommand.RunAsync(options, postgres, output, cancellationToken).ConfigureAwait(false)
                : await ScaffoldCommand.RunAsync(options, session.SqlServer, output, error, cancellationToken).ConfigureAwait(false);
        });

        var templateProcedure = new Option<string>("--procedure") { Description = "The procedure, schema.name." };
        var sql = new Option<string>("--sql") { Description = "A statement instead of a procedure." };
        var parameter = new Option<string[]>("--param") { Description = "A parameter of --sql: \"@name type\" (repeat for several)." };
        var name = new Option<string>("--name") { Description = "Name of the result type (default: the procedure's name + Result)." };
        var runOnFixture = new Option<bool>("--run-on-fixture") { Description = "If SQL Server can't describe it, run it to learn its shape (NULL parameters, rolled back); only on a database carrying the fixture marker." };
        var (templateNamespace, templateOutput, templateRecords, templateNullable, templateForce) = (Namespace(), OutputDirectory(), Records(), Nullable(), Force());
        var procTemplate = new Command("proc-template", "Write a result type for a procedure or a statement.")
        {
            connectionEnv, project, connectionName, connection, templateProcedure, sql, parameter, name, templateNamespace, templateOutput, templateRecords, templateNullable, templateForce, runOnFixture,
        };
        procTemplate.SetAction(async (parse, cancellationToken) =>
        {
            var options = new ProcTemplateOptions(
                parse.GetValue(templateProcedure), parse.GetValue(sql), parse.GetValue(parameter) ?? [], parse.GetValue(name),
                parse.GetValue(templateNamespace)!, parse.GetValue(templateOutput)!, parse.GetValue(templateRecords), parse.GetValue(templateNullable) == "enable",
                parse.GetValue(templateForce), parse.GetValue(runOnFixture));
            ProcTemplateCommand.Validate(options);
            await using var session = await OpenAsync(parse, cancellationToken).ConfigureAwait(false);
            return await ProcTemplateCommand.RunAsync(options, session.SqlServer, output, error, cancellationToken).ConfigureAwait(false);
        });

        var verifyFramework = new Option<string>("--framework") { Description = "Target framework to build and check, for multi-targeted projects (default: the first)." };
        var configuration = new Option<string>("--configuration") { Description = "Build configuration.", DefaultValueFactory = _ => "Debug" };
        var noBuild = new Option<bool>("--no-build") { Description = "Use the existing build output." };
        var assembly = new Option<string>("--assembly") { Description = "Check this built assembly (a .dll) instead of building a project." };
        var fixture = new Option<bool>("--fixture") { Description = "Let queries SQL Server can't describe run to learn their shape (NULL parameters, rolled back); only on a database carrying the fixture marker." };
        var allowInconclusive = new Option<bool>("--allow-inconclusive") { Description = "Exit 0 even when some queries could not be checked." };
        var verify = new Command("verify", "Check what a built project asks of the database: its registered queries and table metadata (read from the built assembly without loading it).")
        {
            connectionEnv, project, connectionName, connection, provider, verifyFramework, configuration, noBuild, assembly, fixture, allowInconclusive,
        };
        verify.SetAction((parse, cancellationToken) =>
        {
            var options = new VerifyOptions(parse.GetValue(project), parse.GetValue(verifyFramework), parse.GetValue(configuration)!, parse.GetValue(noBuild), parse.GetValue(assembly), parse.GetValue(fixture), parse.GetValue(allowInconclusive));

            // The connection is resolved before the build (a mistyped variable shouldn't cost one), opened after it.
            var connect = Connector(parse, projectIsTarget: true);
            return VerifyCommand.RunAsync(options, connect, services.RunProcess, output, error, cancellationToken);
        });

        var check = new Option<bool>("--check") { Description = "Don't write: exit 1 when the descriptions file is missing a query, stale, or differs from what the database reports (CI)." };
        var descriptionsFile = new Option<string>("--output") { Description = "The descriptions file (default: SqlDescriptions.cs in the project's directory)." };
        var prepareForce = new Option<bool>("--force") { Description = "Replace the descriptions file even if oam sql prepare didn't write it." };
        var prepare = new Command("prepare", "PostgreSQL: describe every [Sql] query of a built project (PostgreSQL parses it, nothing runs) and write the descriptions the build checks the queries against.")
        {
            connectionEnv, project, connectionName, connection, verifyFramework, configuration, noBuild, assembly, check, descriptionsFile, prepareForce,
        };
        prepare.SetAction((parse, cancellationToken) =>
        {
            var options = new PrepareOptions(
                new VerifyOptions(parse.GetValue(project), parse.GetValue(verifyFramework), parse.GetValue(configuration)!, parse.GetValue(noBuild), parse.GetValue(assembly), false, false),
                parse.GetValue(check),
                parse.GetValue(descriptionsFile),
                parse.GetValue(prepareForce));
            PrepareCommand.Validate(options);
            var connect = Connector(parse, projectIsTarget: true);
            return PrepareCommand.RunAsync(options, ct => connect(SqlProvider.Postgres, ct), services.RunProcess, output, error, cancellationToken);
        });

        var doctorProject = new Option<string>("--project") { Description = "The project to check (a .csproj or its directory).", DefaultValueFactory = _ => "." };
        var framework = new Option<string>("--framework") { Description = "Target framework to check, for multi-targeted projects (default: the first)." };
        var doctor = new Command("doctor", "Check a project's OpenAutoMapper wiring (builds it).") { doctorProject, framework };
        doctor.SetAction((parse, cancellationToken) =>
            DoctorCommand.RunAsync(new DoctorOptions(parse.GetValue(doctorProject)!, parse.GetValue(framework)), services.RunProcess, output, error, cancellationToken));

        return new RootCommand("oam: tools for OpenAutoMapper.Sql. Connection strings and passwords are never printed.")
        {
            new Command("sql", "Scaffolding and checks for SQL Server and PostgreSQL.") { scaffold, procTemplate, verify, prepare },
            doctor,
        };

        Task<OpenedSession> OpenAsync(ParseResult parse, CancellationToken cancellationToken) => Connector(parse, projectIsTarget: false)(null, cancellationToken);

        // The provider: --provider, else what the caller knows (the project's queries), else the connection string's keys.
        Func<SqlProvider?, CancellationToken, Task<OpenedSession>> Connector(ParseResult parse, bool projectIsTarget)
        {
            var chosen = Providers.Parse(parse.GetValue(provider));
            if (services.Session is { } lent)
            {
                return (_, _) => Task.FromResult(new OpenedSession(lent, null));
            }

            // For verify, --project is the project to check; it holds the connection only with --connection-name.
            var name = parse.GetValue(connectionName);
            var configurationProject = projectIsTarget ? (name is null ? null : parse.GetValue(project) ?? ".") : parse.GetValue(project);
            var connectionString = ConnectionResolver.Resolve(
                new ConnectionOptions(parse.GetValue(connectionEnv), configurationProject, name, parse.GetValue(connection)),
                redactor,
                error,
                services.Environment,
                services.UserSecretsRoot);
            return (known, cancellationToken) => services.OpenSession(connectionString, chosen ?? known ?? Providers.Detect(connectionString), cancellationToken);
        }
    }
}
