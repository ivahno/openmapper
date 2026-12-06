using System.Text.Json;
using OpenAutoMapper.Cli.Commands;

namespace OpenAutoMapper.Cli.Infrastructure;

/// <summary>Asks dotnet/MSBuild about a project (properties as JSON), shared by doctor and verify.</summary>
internal static class Dotnet
{
    /// <summary>The project's target framework, or the first of its target frameworks.</summary>
    public static async Task<string> FrameworkAsync(string project, ProcessRunner run, CancellationToken cancellationToken)
    {
        var properties = await PropertiesAsync(run, ["msbuild", project, "-nologo", "-nodeReuse:false", "-getProperty:TargetFramework", "-getProperty:TargetFrameworks"], project, "read the target framework of", cancellationToken).ConfigureAwait(false);
        var single = properties.GetValueOrDefault("TargetFramework");
        return !string.IsNullOrEmpty(single)
            ? single
            : properties.GetValueOrDefault("TargetFrameworks")?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault()
                ?? throw new CliException($"{Path.GetFileName(project)} has no target framework.");
    }

    /// <summary>Runs dotnet with -getProperty switches and returns the properties it printed.</summary>
    public static async Task<IReadOnlyDictionary<string, string>> PropertiesAsync(ProcessRunner run, IReadOnlyList<string> arguments, string project, string what, CancellationToken cancellationToken)
    {
        var result = await run("dotnet", arguments, Path.GetDirectoryName(Path.GetFullPath(project))!, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new CliException($"Can't {what} {Path.GetFileName(project)}:\n{Tail(result.Output + result.Error)}");
        }

        // MSBuild prints JSON for several -getProperty switches, but the bare value for one.
        var requested = arguments.Where(a => a.StartsWith("-getProperty:", StringComparison.Ordinal)).Select(a => a.Substring("-getProperty:".Length)).ToList();
        var text = result.Output.Trim();
        if (requested.Count == 1 && !arguments.Any(a => a.StartsWith("-getItem:", StringComparison.Ordinal)) && !text.StartsWith('{'))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal) { [requested[0]] = text };
        }

        try
        {
            using var json = JsonDocument.Parse(result.Output);
            var properties = json.RootElement.TryGetProperty("Properties", out var p) ? p : json.RootElement;
            return properties.EnumerateObject().ToDictionary(e => e.Name, e => e.Value.GetString() ?? "", StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            throw new CliException($"Can't {what} {Path.GetFileName(project)}; MSBuild printed:\n{Tail(result.Output)}");
        }
    }

    public static string Tail(string text)
    {
        var lines = text.Split('\n').Where(l => l.Trim().Length > 0).ToList();
        return string.Join("\n", lines.Skip(Math.Max(0, lines.Count - 15)));
    }
}
