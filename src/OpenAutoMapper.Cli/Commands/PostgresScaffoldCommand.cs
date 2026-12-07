using Npgsql;
using OpenAutoMapper.Cli.Infrastructure;
using OpenAutoMapper.Cli.Scaffold;
using OpenAutoMapper.Sql.Postgres;

namespace OpenAutoMapper.Cli.Commands;

/// <summary>
/// oam sql scaffold against PostgreSQL: row types for tables and views. No table metadata: the PostgreSQL generator
/// checks each query against what the database describes (oam sql prepare), not against [SqlColumn] metadata.
/// </summary>
internal static class PostgresScaffoldCommand
{
    // Every user relation's columns in one round trip.
    private const string ColumnsSql =
        "select n.nspname, c.relname, c.relkind in ('v', 'm'), a.attname, format_type(a.atttypid, a.atttypmod), not a.attnotnull " +
        "from pg_catalog.pg_class c join pg_catalog.pg_namespace n on n.oid = c.relnamespace " +
        "join pg_catalog.pg_attribute a on a.attrelid = c.oid and a.attnum > 0 and not a.attisdropped " +
        "where c.relkind in ('r', 'p', 'v', 'm', 'f') and not c.relispartition " +
        "and n.nspname not in ('pg_catalog', 'information_schema') and n.nspname not like 'pg\\_toast%' and n.nspname not like 'pg\\_temp%' " +
        "order by n.nspname, c.relname, a.attnum";

    public static async Task<int> RunAsync(ScaffoldOptions options, PostgresSession session, TextWriter output, CancellationToken cancellationToken)
    {
        if (options.MetadataOnly || options.VerifyTypes || options.Procedures.Count > 0)
        {
            throw new CliException("PostgreSQL has no table metadata to write or check, and no procedure results: the build checks each query against its description (oam sql prepare). Drop --metadata-only, --verify-types and --procedure.");
        }

        var relations = new List<(string Schema, string Name, bool IsView)>();
        var columnsOf = new Dictionary<(string Schema, string Name), List<CatalogColumn>>();
        var command = (NpgsqlCommand)session.CreateCommand(ColumnsSql);
        await using (command.ConfigureAwait(false))
        {
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var key = (reader.GetString(0), reader.GetString(1));
                    var isView = reader.GetBoolean(2);
                    if (!columnsOf.TryGetValue(key, out var list))
                    {
                        columnsOf[key] = list = new List<CatalogColumn>();
                        relations.Add((key.Item1, key.Item2, isView));
                    }

                    // A view's columns are never NOT NULL in the catalog, so its members are all nullable.
                    list.Add(new CatalogColumn(reader.GetString(3), reader.GetString(4), reader.GetBoolean(5) || isView));
                }
            }
        }

        var everything = options.Tables.Count == 0 && options.Views.Count == 0;
        var selected = relations
            .Where(r => options.Schemas.Count == 0 || options.Schemas.Any(s => string.Equals(s, r.Schema, StringComparison.Ordinal)))
            .Where(r => everything || ScaffoldCommand.Matches(r.IsView ? options.Views : options.Tables, r.Schema, r.Name))
            .ToList();
        if (selected.Count == 0)
        {
            throw new CliException("Nothing matched the --schema, --table and --view filters.");
        }

        var writer = new WriterOptions(options.Namespace, options.Records, options.NullableAnnotations, Postgres: true);
        var typeNames = ScaffoldCommand.TypeNames(selected.Select(r => (r.Schema, r.Name)).ToList());
        var files = new List<(string Path, string Text)>();
        foreach (var (schema, name, isView) in selected)
        {
            var type = typeNames[(schema, name)];
            files.Add((Path.Combine(options.Output, type + ".cs"), CSharpWriter.RowType(type, $"A row of {(isView ? "view" : "table")} {schema}.{name}", columnsOf[(schema, name)], writer)));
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

        output.WriteLine($"Wrote {files.Count} row type(s) to {options.Output}.");
        foreach (var (path, _) in files)
        {
            output.WriteLine("  " + Path.GetFileName(path));
        }

        return 0;
    }
}
