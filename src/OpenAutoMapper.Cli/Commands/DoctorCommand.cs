using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using OpenAutoMapper.Cli.Infrastructure;
using OpenAutoMapper.Cli.Scaffold;

namespace OpenAutoMapper.Cli.Commands;

internal sealed record DoctorOptions(string Project, string? Framework);

internal sealed record ProcessResult(int ExitCode, string Output, string Error);

/// <summary>Runs a program and collects its output (dotnet, for doctor); replaceable in tests.</summary>
internal delegate Task<ProcessResult> ProcessRunner(string fileName, IReadOnlyList<string> arguments, string workingDirectory, CancellationToken cancellationToken);

/// <summary>
/// oam doctor: checks a project's wiring, the 1.0.0 packaging lesson: each OpenAutoMapper generator is an analyzer
/// exactly once, the SQL generator is the merged one, OpenAutoMapper packages share one version, and no table metadata
/// is declared twice. Builds the project to see its analyzers. 0 healthy, 1 problems, 2 couldn't check.
/// </summary>
internal static class DoctorCommand
{
    private const string MapperGenerator = "OpenAutoMapper.Generator.dll";
    private const string SqlGenerator = "OpenAutoMapper.Sql.SqlServer.Generator.dll";

    public static async Task<int> RunAsync(DoctorOptions options, ProcessRunner run, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var project = Path.GetFullPath(Projects.File(options.Project));
        var directory = Path.GetDirectoryName(project)!;
        var framework = options.Framework ?? await FrameworkAsync(project, directory, run, cancellationToken).ConfigureAwait(false);
        var build = await run("dotnet", ["build", project, "-f", framework, "-nologo", "-nodeReuse:false", "-getItem:Analyzer", "-getProperty:ProjectAssetsFile"], directory, cancellationToken).ConfigureAwait(false);
        if (build.ExitCode != 0)
        {
            error.WriteLine($"error: building {Path.GetFileName(project)} ({framework}) failed, so its analyzers can't be listed:");
            error.WriteLine(Tail(build.Output + build.Error));
            return 2;
        }

        IReadOnlyList<string> analyzers;
        string? assetsFile;
        try
        {
            (analyzers, assetsFile) = ParseBuild(build.Output);
        }
        catch (JsonException)
        {
            error.WriteLine("error: the build printed something other than the analyzer list it was asked for:");
            error.WriteLine(Tail(build.Output));
            return 2;
        }

        var packages = Packages(assetsFile);
        var metadata = MetadataFileReader.Read(MetadataFileReader.Files(directory));
        var findings = Diagnose(analyzers, packages, metadata, AssemblyReferences);

        output.WriteLine($"{Path.GetFileName(project)} ({framework}):");
        foreach (var finding in findings)
        {
            output.WriteLine("  " + finding);
        }

        var problems = findings.Count(f => f.StartsWith("problem:", StringComparison.Ordinal));
        output.WriteLine(problems == 0 ? "No problems found." : $"{problems} problem(s) found.");
        return problems == 0 ? 0 : 1;
    }

    /// <summary>The checks themselves, on what the build reported (testable without building).</summary>
    internal static IReadOnlyList<string> Diagnose(
        IReadOnlyList<string> analyzers,
        IReadOnlyDictionary<string, string> packages,
        MetadataFiles metadata,
        Func<string, IReadOnlyList<string>> referencesOf)
    {
        var findings = new List<string>();
        Generator(findings, analyzers, packages, MapperGenerator, "OpenAutoMapper", "mappers");
        var sql = Generator(findings, analyzers, packages, SqlGenerator, "OpenAutoMapper.Sql.SqlServer", "[Sql] method bodies");
        if (sql is not null)
        {
            findings.Add(referencesOf(sql).Any(r => r.StartsWith("Microsoft.SqlServer.TransactSql.ScriptDom", StringComparison.Ordinal))
                ? $"problem: {sql} is not the merged SQL generator: it loads ScriptDom from the analyzer folder, where another analyzer's copy of another version can win. Use the one in the OpenAutoMapper.Sql.SqlServer package."
                : "ok: the SQL generator carries its own T-SQL parser (merged).");
        }

        var versions = packages.Where(p => p.Key.StartsWith("OpenAutoMapper", StringComparison.Ordinal)).ToList();
        if (versions.Select(p => p.Value).Distinct(StringComparer.Ordinal).Count() > 1)
        {
            findings.Add("problem: OpenAutoMapper packages differ in version: " + string.Join(", ", versions.Select(p => $"{p.Key} {p.Value}")) + ". Use one version for all of them.");
        }
        else if (versions.Count > 0)
        {
            findings.Add($"ok: OpenAutoMapper packages share version {versions[0].Value}.");
        }

        foreach (var duplicate in metadata.Duplicates)
        {
            findings.Add("problem: " + duplicate + ".");
        }

        if (metadata.MetadataMarkers > 1)
        {
            findings.Add($"problem: [assembly: SqlMetadata] appears {metadata.MetadataMarkers} times; keep one metadata file per project.");
        }

        if (metadata.Tables.Count > 0 && metadata.Duplicates.Count == 0)
        {
            findings.Add($"ok: table metadata for {metadata.Tables.Count} table(s) and view(s), none declared twice.");
        }

        foreach (var problem in metadata.Problems)
        {
            findings.Add("note: " + problem);
        }

        return findings;
    }

    private static string? Generator(List<string> findings, IReadOnlyList<string> analyzers, IReadOnlyDictionary<string, string> packages, string file, string package, string what)
    {
        var found = analyzers.Where(a => string.Equals(Path.GetFileName(a), file, StringComparison.OrdinalIgnoreCase)).ToList();
        if (found.Count > 1)
        {
            findings.Add($"problem: {file} is an analyzer {found.Count} times ({string.Join(", ", found)}); its {what} are generated twice (duplicate type errors). Reference it once.");
        }
        else if (found.Count == 1)
        {
            findings.Add($"ok: {file} is an analyzer once.");
            return found[0];
        }
        else if (packages.ContainsKey(package))
        {
            findings.Add($"problem: {package} is referenced but {file} is not an analyzer, so no {what} are generated.");
        }

        return null;
    }

    private static async Task<string> FrameworkAsync(string project, string directory, ProcessRunner run, CancellationToken cancellationToken)
    {
        var result = await run("dotnet", ["msbuild", project, "-nologo", "-nodeReuse:false", "-getProperty:TargetFramework", "-getProperty:TargetFrameworks"], directory, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new CliException($"Can't read the target framework of {Path.GetFileName(project)}:\n{Tail(result.Output + result.Error)}");
        }

        JsonDocument json;
        try
        {
            json = JsonDocument.Parse(result.Output);
        }
        catch (JsonException)
        {
            throw new CliException($"Can't read the target framework of {Path.GetFileName(project)}; MSBuild printed:\n{Tail(result.Output)}");
        }

        using var _ = json;
        var properties = json.RootElement.GetProperty("Properties");
        var single = properties.GetProperty("TargetFramework").GetString();
        return !string.IsNullOrEmpty(single)
            ? single
            : properties.GetProperty("TargetFrameworks").GetString()?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault()
                ?? throw new CliException($"{Path.GetFileName(project)} has no target framework.");
    }

    internal static (IReadOnlyList<string> Analyzers, string? AssetsFile) ParseBuild(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var analyzers = root.TryGetProperty("Items", out var items) && items.TryGetProperty("Analyzer", out var list)
            ? list.EnumerateArray().Select(a => a.TryGetProperty("FullPath", out var full) ? full.GetString()! : a.GetProperty("Identity").GetString()!).ToList()
            : [];
        var assets = root.TryGetProperty("Properties", out var properties) && properties.TryGetProperty("ProjectAssetsFile", out var file) ? file.GetString() : null;
        return (analyzers, string.IsNullOrEmpty(assets) ? null : assets);
    }

    /// <summary>Package (and project) names and versions from project.assets.json.</summary>
    internal static IReadOnlyDictionary<string, string> Packages(string? assetsFile)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (assetsFile is null || !File.Exists(assetsFile))
        {
            return result;
        }

        using var document = JsonDocument.Parse(File.ReadAllText(assetsFile));
        if (document.RootElement.TryGetProperty("libraries", out var libraries))
        {
            foreach (var library in libraries.EnumerateObject())
            {
                var slash = library.Name.IndexOf('/', StringComparison.Ordinal);
                if (slash > 0)
                {
                    result[library.Name.Substring(0, slash)] = library.Name.Substring(slash + 1);
                }
            }
        }

        return result;
    }

    private static IReadOnlyList<string> AssemblyReferences(string path)
    {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        return reader.AssemblyReferences.Select(h => reader.GetString(reader.GetAssemblyReference(h).Name)).ToList();
    }

    private static string Tail(string text)
    {
        var lines = text.Split('\n').Where(l => l.Trim().Length > 0).ToList();
        return string.Join("\n", lines.Skip(Math.Max(0, lines.Count - 15)));
    }
}
