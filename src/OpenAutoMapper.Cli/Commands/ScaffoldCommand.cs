using OpenAutoMapper.Cli.Infrastructure;
using OpenAutoMapper.Cli.Scaffold;
using OpenAutoMapper.Sql.Schema;
using OpenAutoMapper.Sql.SqlServer;
using OpenAutoMapper.Sql.Testing;

namespace OpenAutoMapper.Cli.Commands;

internal sealed record ScaffoldOptions(
    IReadOnlyList<string> Schemas,
    IReadOnlyList<string> Tables,
    IReadOnlyList<string> Views,
    IReadOnlyList<string> Procedures,
    string Namespace,
    string Output,
    bool Records,
    bool NullableAnnotations,
    bool Force,
    bool MetadataOnly,
    string MetadataFile,
    bool VerifyTypes);

/// <summary>oam sql scaffold: metadata and row types from the database, or --verify-types to check existing metadata.</summary>
internal static class ScaffoldCommand
{
    /// <summary>Checks the options before anything connects.</summary>
    public static void Validate(ScaffoldOptions options)
    {
        if (options.MetadataOnly && options.Procedures.Count > 0)
        {
            throw new CliException("--metadata-only writes table metadata only; drop --procedure, or scaffold procedure result types in a separate run.");
        }
    }

    public static async Task<int> RunAsync(ScaffoldOptions options, SqlServerSession session, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        Validate(options);
        if (options.VerifyTypes)
        {
            return await VerifyAsync(options, session, output, error, cancellationToken).ConfigureAwait(false);
        }

        var catalog = new SqlServerCatalog(session);
        var objects = (await catalog.ObjectsAsync(cancellationToken).ConfigureAwait(false))
            .Where(o => options.Schemas.Count == 0 || options.Schemas.Any(s => string.Equals(s, o.Schema, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        var everything = options.Tables.Count == 0 && options.Views.Count == 0 && options.Procedures.Count == 0;
        var selected = objects
            .Where(o => everything || Matches(o.IsView ? options.Views : options.Tables, o.Schema, o.Name))
            .ToList();
        var procedures = options.Procedures.Count == 0
            ? []
            : (await catalog.ProceduresAsync(cancellationToken).ConfigureAwait(false))
                .Where(p => options.Schemas.Count == 0 || options.Schemas.Any(s => string.Equals(s, p.Schema, StringComparison.OrdinalIgnoreCase)))
                .Where(p => Matches(options.Procedures, p.Schema, p.Name))
                .ToList();
        if (options.MetadataOnly && selected.Count == 0)
        {
            throw new CliException("--metadata-only needs tables or views; the filters matched none.");
        }

        if (selected.Count == 0 && procedures.Count == 0)
        {
            throw new CliException("Nothing matched the --schema, --table, --view and --procedure filters.");
        }

        // One broken or unreadable object (a view over a dropped column, a table the login can't read) must not
        // stop the rest: it is skipped and named, and the exit code says the output is incomplete.
        var allFlags = selected.Count > 1 ? await catalog.AllColumnFlagsAsync(cancellationToken).ConfigureAwait(false) : null;
        var tables = new List<CatalogTable>();
        var skipped = new List<string>();
        foreach (var (schema, name, isView) in selected)
        {
            try
            {
                Dictionary<string, (bool Key, bool Identity, bool Computed, string Type)>? preloaded = null;
                allFlags?.TryGetValue((schema, name), out preloaded);
                tables.Add(await catalog.TableAsync(schema, name, isView, cancellationToken, preloaded).ConfigureAwait(false));
            }
            catch (Exception exception) when (exception is SqlDescribeException or CliException or Microsoft.Data.SqlClient.SqlException)
            {
                skipped.Add($"{schema}.{name}");
                error.WriteLine($"warning: skipped {schema}.{name}: {exception.Message}");
            }
        }

        var writer = new WriterOptions(options.Namespace, options.Records, options.NullableAnnotations);
        var files = new List<(string Path, string Text)>();

        // Only with tables or views: scaffolding procedures alone must not replace the project's metadata file.
        if (tables.Count > 0)
        {
            files.Add((Path.Combine(options.Output, options.MetadataFile), CSharpWriter.Metadata(tables, await catalog.DefaultSchemaAsync(cancellationToken).ConfigureAwait(false))));
        }

        if (!options.MetadataOnly)
        {
            var typeNames = TypeNames(tables.Select(t => (t.Schema, t.Name)).Concat(procedures.Select(p => (p.Schema, p.Name + "Result"))).ToList());
            foreach (var table in tables)
            {
                var type = typeNames[(table.Schema, table.Name)];
                files.Add((Path.Combine(options.Output, type + ".cs"), CSharpWriter.RowType(type, $"A row of {(table.IsView ? "view" : "table")} {Names.Quote(table.Schema)}.{Names.Quote(table.Name)}", table.Columns, writer)));
            }

            foreach (var (schema, name) in procedures)
            {
                CatalogProcedure procedure;
                try
                {
                    procedure = await catalog.ProcedureAsync(schema, name, runOnFixture: false, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is SqlDescribeException or CliException or Microsoft.Data.SqlClient.SqlException)
                {
                    skipped.Add($"{schema}.{name}");
                    error.WriteLine($"warning: skipped {schema}.{name}: {exception.Message}");
                    continue;
                }

                var type = typeNames[(schema, name + "Result")];
                var source = $"A row of the result of procedure {Names.Quote(schema)}.{Names.Quote(name)}";
                if (procedure.Result is null)
                {
                    error.WriteLine($"warning: {procedure.FullName}: SQL Server can't describe its result without running it ({procedure.NotDescribableReason}); wrote a stub to fill in, or run oam sql proc-template --run-on-fixture.");
                    files.Add((Path.Combine(options.Output, type + ".cs"), CSharpWriter.Stub(type, source, procedure.NotDescribableReason ?? "", writer)));
                }
                else
                {
                    files.Add((Path.Combine(options.Output, type + ".cs"), CSharpWriter.RowType(type, source, procedure.Result, writer, Usage(procedure, type), procedure: true)));
                }
            }
        }

        var existing = files.Where(f => File.Exists(f.Path)).Select(f => f.Path).ToList();
        if (existing.Count > 0 && !options.Force)
        {
            throw new CliException("These files exist; add --force to overwrite them: " + string.Join(", ", existing));
        }

        Directory.CreateDirectory(options.Output);
        foreach (var (path, text) in files)
        {
            await File.WriteAllTextAsync(path, text, cancellationToken).ConfigureAwait(false);
        }

        output.WriteLine($"Wrote {files.Count} file(s) to {options.Output}: {tables.Count} table(s) and view(s){(options.MetadataOnly ? " (metadata only)" : "")}{(procedures.Count > 0 ? $", {procedures.Count} procedure result type(s)" : "")}.");
        foreach (var (path, _) in files)
        {
            output.WriteLine("  " + Path.GetFileName(path));
        }

        if (skipped.Count > 0)
        {
            output.WriteLine($"Skipped {skipped.Count} object(s), see the warnings: {string.Join(", ", skipped)}.");
            return 1;
        }

        return 0;
    }

    /// <summary>Compares the metadata files under --output with the database (OM4b table check). 0 match, 1 drift, 2 couldn't check.</summary>
    private static async Task<int> VerifyAsync(ScaffoldOptions options, SqlServerSession session, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var files = File.Exists(options.Output) ? [options.Output] : Directory.Exists(options.Output) ? MetadataFileReader.Files(options.Output) : [];
        var metadata = MetadataFileReader.Read(files);
        foreach (var problem in metadata.Problems)
        {
            error.WriteLine("error: " + problem);
        }

        if (metadata.Problems.Count > 0)
        {
            return 2;
        }

        if (metadata.Tables.Count == 0)
        {
            error.WriteLine($"error: no [assembly: SqlColumn] metadata under {options.Output}. Metadata in a referenced project is checked by oam sql verify, which reads the built assembly.");
            return 2;
        }

        var failed = false;
        var inconclusive = false;
        foreach (var duplicate in metadata.Duplicates)
        {
            output.WriteLine("error: " + duplicate);
            failed = true;
        }

        var verifier = new SchemaVerifier(new SqlServerSchemaDescriber(session));
        foreach (var table in metadata.Tables)
        {
            var report = await verifier.VerifyAsync(table, cancellationToken).ConfigureAwait(false);
            output.WriteLine(report.ToString());
            failed |= report.Outcome == QueryOutcome.Failed;
            inconclusive |= report.Outcome == QueryOutcome.Inconclusive;
        }

        output.WriteLine(failed ? "The metadata doesn't match the database." : inconclusive ? "Some tables could not be checked." : $"The metadata matches the database ({metadata.Tables.Count} table(s) and view(s)).");
        return failed ? 1 : inconclusive ? 2 : 0;
    }

    internal static bool Matches(IReadOnlyList<string> patterns, string schema, string name) =>
        patterns.Any(p => Names.Matches(p, name) || Names.Matches(p, schema + "." + name));

    /// <summary>One C# type name per object; a name taken twice (two schemas) gets its schema as a prefix.</summary>
    internal static Dictionary<(string Schema, string Name), string> TypeNames(IReadOnlyList<(string Schema, string Name)> objects)
    {
        var plain = objects.GroupBy(o => Names.Identifier(o.Name).TrimStart('@'), StringComparer.Ordinal).ToList();
        var result = new Dictionary<(string, string), string>();
        foreach (var group in plain)
        {
            foreach (var o in group)
            {
                result[o] = group.Count() == 1 ? group.Key : Names.Identifier(o.Schema).TrimStart('@') + group.Key;
            }
        }

        return result;
    }

    internal static string Usage(CatalogProcedure procedure, string type)
    {
        var parameters = procedure.Parameters.Select(p => p.IsTable
            ? $"[SqlParam(\"{p.StoreType}\", IsTableType = true)] IEnumerable<...> {p.Name.TrimStart('@')}"
            : $"[SqlParam(\"{p.StoreType}\")] {Names.ClrType(p.StoreType) ?? "object"} {p.Name.TrimStart('@')}");
        return $"Use: [Sql(\"{procedure.ExecSql}\")] static partial Task<IReadOnlyList<{type}>> {Names.Identifier(procedure.Name).TrimStart('@')}Async(ISqlSession session, {string.Concat(parameters.Select(p => p + ", "))}CancellationToken cancellationToken);";
    }
}
