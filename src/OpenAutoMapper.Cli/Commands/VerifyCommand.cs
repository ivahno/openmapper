using System.Text.Json;
using OpenAutoMapper.Cli.Infrastructure;
using OpenAutoMapper.Sql.Schema;
using OpenAutoMapper.Sql.Testing;

namespace OpenAutoMapper.Cli.Commands;

internal sealed record VerifyOptions(string? Project, string? Framework, string Configuration, bool NoBuild, string? Assembly, bool Fixture, bool AllowInconclusive);

/// <summary>The built assembly, and the assemblies it was compiled against when the build said (null: unknown).</summary>
internal sealed record BuildOutput(string Path, IReadOnlyList<string>? References);

/// <summary>A table's metadata and the assembly it came from (the project's own, or a referenced one).</summary>
internal sealed record TableSource(TableMetadata Table, string Assembly);

/// <summary>What a built assembly asks of the database.</summary>
internal sealed record VerifyTarget(
    string AssemblyPath,
    IReadOnlyList<RegisteredQuery> Queries,
    IReadOnlyList<TableSource> Tables,
    IReadOnlyList<string> Duplicates,
    IReadOnlyList<string> Notes,
    IReadOnlyDictionary<string, string> DescriptionKeys,
    IReadOnlySet<(string Name, string Key)> DescribedPairs);

/// <summary>
/// oam sql verify: reads what a built project asks of the database (the [SqlQuery] registries and the [SqlColumn]
/// metadata of the assembly and of the assemblies it was compiled against) from the DLLs' metadata, without loading
/// them, and checks it against the database (OpenAutoMapper.Sql.Testing). 0 match, 1 drift, 2 couldn't check.
/// </summary>
internal static class VerifyCommand
{
    public static async Task<int> RunAsync(VerifyOptions options, Func<SqlProvider?, CancellationToken, Task<OpenedSession>> openSession, ProcessRunner run, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var build = await AssemblyPathAsync(options, run, cancellationToken).ConfigureAwait(false);
        var target = Collect(build);
        foreach (var note in target.Notes)
        {
            error.WriteLine(note);
        }

        if (target.Queries.Count == 0 && target.Tables.Count == 0)
        {
            error.WriteLine($"error: {Path.GetFileName(build.Path)} and the assemblies it was built with register no queries and declare no table metadata. Is the SQL generator wired (oam doctor)?");
            return 2;
        }

        var provider = Providers.Of(target.Queries);
        if (target.Tables.Count == 0 && provider != SqlProvider.Postgres)
        {
            error.WriteLine("warning: no table metadata ([assembly: SqlColumn] with [SqlMetadata]) was found, so the table check doesn't run; it is what covers parameter types and OUTPUT table variables.");
        }

        // PostgreSQL: a query without a current description was not checked at build time (OMSQL021).
        var undescribed = target.Queries
            .Where(q => Providers.IsPostgres(q) && !target.DescribedPairs.Contains((q.Name, q.DescriptionKey)))
            .Select(q => q.Name)
            .ToList();
        if (undescribed.Count > 0)
        {
            error.WriteLine($"note: {undescribed.Count} quer{(undescribed.Count == 1 ? "y was" : "ies were")} not checked at build time (no current description; run oam sql prepare): {string.Join(", ", undescribed)}");
        }

        var sources = target.Tables.Select(t => t.Assembly).Distinct(StringComparer.Ordinal).ToList();
        output.WriteLine($"Checking {Path.GetFileName(build.Path)}: {target.Queries.Count} quer{(target.Queries.Count == 1 ? "y" : "ies")}, {target.Tables.Count} table(s) and view(s){(sources.Count == 0 ? "" : " from " + string.Join(", ", sources))}.");
        foreach (var duplicate in target.Duplicates)
        {
            output.WriteLine("error: " + duplicate);
        }

        await using var session = await openSession(provider, cancellationToken).ConfigureAwait(false);
        if (provider is { } expected && session.Provider != expected)
        {
            throw new CliException($"The project's queries are {Providers.Name(expected)} queries, but the connection is {Providers.Name(session.Provider)}.");
        }

        var verifier = new SchemaVerifier(session.Describer(), new SchemaVerifierOptions { RunUndescribableOnFixture = options.Fixture });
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
        var passed = reports.Count - failed - inconclusive;
        output.WriteLine($"{reports.Count} checked: {passed} passed, {failed} failed, {inconclusive} not checked.");
        if (failed > 0 || target.Duplicates.Count > 0)
        {
            return 1;
        }

        if (inconclusive > 0 && passed == 0)
        {
            output.WriteLine("Nothing could be checked (see above), which --allow-inconclusive doesn't accept.");
            return 2;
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

    /// <summary>
    /// The DLL to read: --assembly, or the project's TargetPath (built first unless --no-build). A build also reports
    /// ReferencePath, the exact assemblies the compiler (and so the generator) saw.
    /// </summary>
    internal static async Task<BuildOutput> AssemblyPathAsync(VerifyOptions options, ProcessRunner run, CancellationToken cancellationToken)
    {
        if (options.Assembly is not null)
        {
            return File.Exists(options.Assembly) ? new BuildOutput(Path.GetFullPath(options.Assembly), null) : throw new CliException($"No assembly at {options.Assembly}.");
        }

        var project = Path.GetFullPath(Projects.File(options.Project ?? "."));
        var framework = options.Framework ?? await Dotnet.FrameworkAsync(project, run, cancellationToken).ConfigureAwait(false);
        string? path;
        IReadOnlyList<string>? references = null;
        if (options.NoBuild)
        {
            var properties = await Dotnet.PropertiesAsync(run, ["msbuild", project, "-nologo", "-nodeReuse:false", $"-p:Configuration={options.Configuration}", $"-p:TargetFramework={framework}", "-getProperty:TargetPath", "-getProperty:TargetFramework"], project, "find the output of", cancellationToken).ConfigureAwait(false);
            path = properties.GetValueOrDefault("TargetPath");
        }
        else
        {
            // -t:Build is needed: without a named target, -getProperty/-getItem report after evaluation and nothing is built
            // (and ReferencePath, filled during the build, is empty). OamSqlPrepare keeps a query not described yet (OMSQL021)
            // a warning, so it doesn't stop the build that oam sql prepare needs to describe it; nothing else changes.
            var (result, jsonOutput) = await Dotnet.RunForResultAsync(run, ["build", project, "-t:Build", "-c", options.Configuration, "-f", framework, "-nologo", "-nodeReuse:false", "-p:OamSqlPrepare=true", "-getProperty:TargetPath", "-getItem:ReferencePath"], Path.GetDirectoryName(project)!, cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                throw new CliException($"Can't build {Path.GetFileName(project)}:\n{Dotnet.Tail(result.Output + result.Error)}");
            }

            try
            {
                using var json = Dotnet.ParseJson(jsonOutput);
                path = json.RootElement.GetProperty("Properties").GetProperty("TargetPath").GetString();
                references = json.RootElement.TryGetProperty("Items", out var items) && items.TryGetProperty("ReferencePath", out var list)
                    ? list.EnumerateArray().Select(r => r.TryGetProperty("FullPath", out var full) ? full.GetString()! : r.GetProperty("Identity").GetString()!).ToList()
                    : [];
            }
            catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                throw new CliException($"Can't read the build output of {Path.GetFileName(project)}; MSBuild printed:\n{Dotnet.Tail(jsonOutput)}");
            }
        }

        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            throw new CliException($"No built assembly at '{path}'{(options.NoBuild ? "; build the project first, or drop --no-build" : "")}.");
        }

        return new BuildOutput(path, references);
    }

    /// <summary>
    /// Reads the registries and the metadata: the assembly's own, and those of the assemblies it was built with (the
    /// build's ReferencePath; without a build, every assembly beside it, as references alone miss a project used
    /// only for its metadata: the compiler drops unused references). Metadata counts only from assemblies carrying
    /// [SqlMetadata], as in the generator.
    /// </summary>
    internal static VerifyTarget Collect(BuildOutput build)
    {
        var notes = new List<string>();
        IEnumerable<string> candidates;
        if (build.References is { } references)
        {
            candidates = references;
        }
        else
        {
            var directory = Path.GetDirectoryName(build.Path)!;
            notes.Add($"note: without a build, every assembly in {directory} is read; with --project (and a build) only the ones the project was compiled against.");
            candidates = Directory.EnumerateFiles(directory, "*.dll");
        }

        var primary = SqlAssemblyMetadata.ReadFile(build.Path);
        var queries = new List<RegisteredQuery>(primary.Queries);
        var descriptionKeys = new Dictionary<string, string>(primary.DescriptionKeys, StringComparer.Ordinal);
        var describedPairs = new HashSet<(string Name, string Key)>(primary.DescribedPairs);
        var tables = primary.Tables.Select(t => new TableSource(t, Path.GetFileName(build.Path))).ToList();
        foreach (var candidate in candidates
            .Where(f => !string.Equals(Path.GetFullPath(f), Path.GetFullPath(build.Path), StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(f => f, StringComparer.Ordinal))
        {
            try
            {
                var info = SqlAssemblyMetadata.ReadFile(candidate);
                queries.AddRange(info.Queries);
                foreach (var (name, key) in info.DescriptionKeys)
                {
                    descriptionKeys.TryAdd(name, key);
                }

                describedPairs.UnionWith(info.DescribedPairs);

                if (info.HasMetadataMarker)
                {
                    tables.AddRange(info.Tables.Select(t => new TableSource(t, Path.GetFileName(candidate))));
                }
            }
            catch (BadImageFormatException)
            {
                // a native library
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                notes.Add($"warning: can't read {candidate}: {exception.Message}");
            }
        }

        // The generator reads metadata from the project and every referenced assembly with [SqlMetadata]: a column
        // declared in two of them is ambiguous, whatever the database says.
        var duplicates = tables
            .SelectMany(t => t.Table.Columns.Select(c => (Key: $"{t.Table.Schema}.{t.Table.Table}.{c.Column}", t.Assembly)))
            .GroupBy(c => c.Key, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => $"{g.Key} is declared {g.Count()} times ({string.Join(", ", g.Select(c => c.Assembly))}); keep it in one metadata file.")
            .ToList();
        return new VerifyTarget(build.Path, queries.OrderBy(q => q.Name, StringComparer.Ordinal).ToList(), tables, duplicates, notes, descriptionKeys, describedPairs);
    }
}
