using OpenAutoMapper.Cli.Infrastructure;
using OpenAutoMapper.Sql.Schema;
using OpenAutoMapper.Sql.SqlServer;
using OpenAutoMapper.Sql.Testing;

namespace OpenAutoMapper.Cli.Commands;

internal sealed record VerifyOptions(string? Project, string? Framework, string Configuration, bool NoBuild, string? Assembly, bool Fixture, bool AllowInconclusive);

/// <summary>A table's metadata and the assembly it came from (the project's own, or a referenced one).</summary>
internal sealed record TableSource(TableMetadata Table, string Assembly);

/// <summary>What a built assembly asks of the database.</summary>
internal sealed record VerifyTarget(string AssemblyPath, IReadOnlyList<RegisteredQuery> Queries, IReadOnlyList<TableSource> Tables, IReadOnlyList<string> Duplicates);

/// <summary>
/// oam sql verify: reads what a built project asks of the database (the [SqlQuery] registry and the [SqlColumn]
/// metadata, its own and that of referenced assemblies carrying [SqlMetadata]) from the DLL's metadata, without
/// loading it, and checks it against the database (OpenAutoMapper.Sql.Testing). 0 match, 1 drift, 2 couldn't check.
/// </summary>
internal static class VerifyCommand
{
    public static async Task<int> RunAsync(VerifyOptions options, Func<CancellationToken, Task<OpenedSession>> openSession, ProcessRunner run, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var path = await AssemblyPathAsync(options, run, cancellationToken).ConfigureAwait(false);
        var target = Collect(path);
        if (target.Queries.Count == 0 && target.Tables.Count == 0)
        {
            error.WriteLine($"error: {Path.GetFileName(path)} registers no queries and declares no table metadata. Is the SQL generator wired (oam doctor)?");
            return 2;
        }

        var sources = target.Tables.Select(t => t.Assembly).Distinct(StringComparer.Ordinal).ToList();
        output.WriteLine($"Checking {Path.GetFileName(path)}: {target.Queries.Count} quer{(target.Queries.Count == 1 ? "y" : "ies")}, {target.Tables.Count} table(s) and view(s){(sources.Count == 0 ? "" : " from " + string.Join(", ", sources))}.");
        foreach (var duplicate in target.Duplicates)
        {
            output.WriteLine("error: " + duplicate);
        }

        await using var session = await openSession(cancellationToken).ConfigureAwait(false);
        var verifier = new SchemaVerifier(new SqlServerSchemaDescriber(session.Session), new SchemaVerifierOptions { RunUndescribableOnFixture = options.Fixture });
        var reports = new List<CheckReport>();
        foreach (var table in target.Tables)
        {
            reports.Add(await verifier.VerifyAsync(table.Table, cancellationToken).ConfigureAwait(false));
        }

        foreach (var query in target.Queries)
        {
            reports.Add(await verifier.VerifyAsync(query, cancellationToken).ConfigureAwait(false));
        }

        foreach (var report in reports)
        {
            output.WriteLine(report.Outcome == QueryOutcome.Passed && report.Findings.All(f => f.Severity == FindingSeverity.Info) ? "ok: " + report.Name : report.ToString());
        }

        var failed = reports.Count(r => r.Outcome == QueryOutcome.Failed);
        var inconclusive = reports.Count(r => r.Outcome == QueryOutcome.Inconclusive);
        output.WriteLine($"{reports.Count} checked: {reports.Count - failed - inconclusive} passed, {failed} failed, {inconclusive} not checked.");
        if (failed > 0 || target.Duplicates.Count > 0)
        {
            return 1;
        }

        if (inconclusive > 0 && !options.AllowInconclusive)
        {
            output.WriteLine(options.Fixture
                ? "Some could not be checked; see above. Add --allow-inconclusive to accept that."
                : "Some could not be checked; see above. Against a fixture database, --fixture lets queries SQL Server can't describe run (rolled back); or add --allow-inconclusive.");
            return 2;
        }

        return 0;
    }

    /// <summary>The DLL to read: --assembly, or the project's TargetPath (built first unless --no-build).</summary>
    internal static async Task<string> AssemblyPathAsync(VerifyOptions options, ProcessRunner run, CancellationToken cancellationToken)
    {
        if (options.Assembly is not null)
        {
            return File.Exists(options.Assembly) ? Path.GetFullPath(options.Assembly) : throw new CliException($"No assembly at {options.Assembly}.");
        }

        var project = Path.GetFullPath(Projects.File(options.Project ?? "."));
        var framework = options.Framework ?? await Dotnet.FrameworkAsync(project, run, cancellationToken).ConfigureAwait(false);
        string[] arguments = options.NoBuild
            ? ["msbuild", project, "-nologo", "-nodeReuse:false", $"-p:Configuration={options.Configuration}", $"-p:TargetFramework={framework}", "-getProperty:TargetPath", "-getProperty:TargetFramework"]
            : ["build", project, "-c", options.Configuration, "-f", framework, "-nologo", "-nodeReuse:false", "-getProperty:TargetPath", "-getProperty:TargetFramework"];
        var properties = await Dotnet.PropertiesAsync(run, arguments, project, options.NoBuild ? "find the output of" : "build", cancellationToken).ConfigureAwait(false);
        var path = properties.GetValueOrDefault("TargetPath");
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            throw new CliException($"No built assembly at '{path}'{(options.NoBuild ? "; build the project first, or drop --no-build" : "")}.");
        }

        return path;
    }

    /// <summary>
    /// Reads the registry and the metadata: the assembly's own, and that of the assemblies beside it carrying
    /// [SqlMetadata]. The folder, not the assembly's references: a project referenced only for its metadata has
    /// no reference left in the built assembly (the compiler drops unused ones), yet the generator used it.
    /// </summary>
    internal static VerifyTarget Collect(string path)
    {
        var name = Path.GetFileName(path);
        var tables = MetadataRegistry.ReadFile(path).Select(t => new TableSource(t, name)).ToList();
        var directory = Path.GetDirectoryName(path)!;
        foreach (var candidate in Directory.EnumerateFiles(directory, "*.dll").Where(f => !string.Equals(Path.GetFullPath(f), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)).OrderBy(f => f, StringComparer.Ordinal))
        {
            IReadOnlyList<TableMetadata> found;
            try
            {
                found = MetadataRegistry.HasMetadataMarker(candidate) ? MetadataRegistry.ReadFile(candidate) : [];
            }
            catch (BadImageFormatException)
            {
                continue; // a native library
            }

            tables.AddRange(found.Select(t => new TableSource(t, Path.GetFileName(candidate))));
        }

        // The generator reads metadata from the project and every referenced assembly with [SqlMetadata]: a column
        // declared in two of them is ambiguous, whatever the database says.
        var duplicates = tables
            .SelectMany(t => t.Table.Columns.Select(c => (Key: $"{t.Table.Schema}.{t.Table.Table}.{c.Column}", t.Assembly)))
            .GroupBy(c => c.Key, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => $"{g.Key} is declared {g.Count()} times ({string.Join(", ", g.Select(c => c.Assembly))}); keep it in one metadata file.")
            .ToList();
        return new VerifyTarget(path, QueryRegistry.ReadFile(path), tables, duplicates);
    }
}
