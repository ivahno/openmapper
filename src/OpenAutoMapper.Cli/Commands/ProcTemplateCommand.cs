using OpenAutoMapper.Cli.Infrastructure;
using OpenAutoMapper.Cli.Scaffold;
using OpenAutoMapper.Sql.SqlServer;

namespace OpenAutoMapper.Cli.Commands;

internal sealed record ProcTemplateOptions(
    string? Procedure,
    string? Sql,
    IReadOnlyList<string> Parameters,
    string? TypeName,
    string Namespace,
    string Output,
    bool Records,
    bool NullableAnnotations,
    bool Force,
    bool RunOnFixture);

/// <summary>
/// oam sql proc-template: a result type for a procedure or statement. Described when SQL Server can; otherwise, with
/// --run-on-fixture on a database carrying the fixture marker, learned by running it (NULL parameters, rolled back);
/// otherwise a stub to fill in. 0 written from the shape, 1 stub written, 2 error.
/// </summary>
internal static class ProcTemplateCommand
{
    /// <summary>Checks the options before anything connects.</summary>
    public static void Validate(ProcTemplateOptions options)
    {
        if ((options.Procedure is null) == (options.Sql is null))
        {
            throw new CliException("Give either --procedure <schema.name> or --sql <statement> (with --name).");
        }

        if (options.Sql is not null && options.TypeName is null)
        {
            throw new CliException("--sql needs --name for the result type.");
        }

        foreach (var parameter in options.Parameters)
        {
            Parse(parameter);
        }
    }

    public static async Task<int> RunAsync(ProcTemplateOptions options, SqlServerSession session, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        Validate(options);

        var catalog = new SqlServerCatalog(session);
        var writer = new WriterOptions(options.Namespace, options.Records, options.NullableAnnotations);
        string type, source, reasonSource;
        IReadOnlyList<CatalogColumn>? result;
        string? reason;
        string? usage = null;
        if (options.Procedure is not null)
        {
            var dot = options.Procedure.IndexOf('.', StringComparison.Ordinal);
            var schema = dot < 0 ? await catalog.DefaultSchemaAsync(cancellationToken).ConfigureAwait(false) : options.Procedure.Substring(0, dot);
            var name = dot < 0 ? options.Procedure : options.Procedure.Substring(dot + 1);
            var procedure = await catalog.ProcedureAsync(schema, name, options.RunOnFixture, cancellationToken).ConfigureAwait(false);
            type = options.TypeName ?? Names.Identifier(name).TrimStart('@') + "Result";
            source = $"A row of the result of procedure {Names.Quote(schema)}.{Names.Quote(name)}";
            reasonSource = procedure.FullName;
            (result, reason) = (procedure.Result, procedure.NotDescribableReason);
            usage = ScaffoldCommand.Usage(procedure, type);
        }
        else
        {
            var parameters = options.Parameters.Select(Parse).ToList();
            type = options.TypeName!;
            source = "A row of the result of a statement";
            reasonSource = "the statement";
            (result, reason) = await catalog.ResultAsync(type, options.Sql!, parameters, options.RunOnFixture, cancellationToken).ConfigureAwait(false);
        }

        var path = Path.Combine(options.Output, type + ".cs");
        if (File.Exists(path) && !options.Force)
        {
            throw new CliException($"{path} exists; add --force to overwrite it.");
        }

        Directory.CreateDirectory(options.Output);
        if (result is null)
        {
            await File.WriteAllTextAsync(path, CSharpWriter.Stub(type, source, reason ?? "", writer), cancellationToken).ConfigureAwait(false);
            error.WriteLine($"warning: SQL Server can't describe {reasonSource} without running it ({reason}).");
            error.WriteLine(options.RunOnFixture
                ? "It was not run, so the result type is a stub to fill in."
                : "Wrote a stub to fill in. To learn the shape by running it (NULL parameters, rolled back), add --run-on-fixture and point at a database carrying the fixture marker.");
            output.WriteLine("Wrote a stub: " + path);
            return 1;
        }

        await File.WriteAllTextAsync(path, CSharpWriter.RowType(type, source, result, writer, usage, procedure: options.Procedure is not null), cancellationToken).ConfigureAwait(false);
        output.WriteLine($"Wrote {path} ({result.Count} column(s)).");
        return 0;
    }

    /// <summary>"@name type" or "@name schema.TableType READONLY".</summary>
    private static CatalogParameter Parse(string text)
    {
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length is < 2 or > 3 || !parts[0].StartsWith('@') || (parts.Length == 3 && !parts[2].Equals("READONLY", StringComparison.OrdinalIgnoreCase)))
        {
            throw new CliException($"--param '{text}': write it as \"@name type\" or \"@name schema.TableType READONLY\".");
        }

        return new CatalogParameter(parts[0], parts[1], parts.Length == 3);
    }
}
