using System.Text;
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
        if (requested.Count == 1 && !arguments.Any(a => a.StartsWith("-getItem:", StringComparison.Ordinal)) && JsonStart(result.Output) < 0)
        {
            // The value is the last line: anything before it is the build's own output (warnings).
            var lines = result.Output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            return new Dictionary<string, string>(StringComparer.Ordinal) { [requested[0]] = lines.Count == 0 ? "" : lines[^1] };
        }

        try
        {
            using var json = ParseJson(result.Output);
            var properties = json.RootElement.TryGetProperty("Properties", out var p) ? p : json.RootElement;
            return properties.EnumerateObject().ToDictionary(e => e.Name, e => e.Value.GetString() ?? "", StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            throw new CliException($"Can't {what} {Path.GetFileName(project)}; MSBuild printed:\n{Tail(result.Output)}");
        }
    }

    /// <summary>
    /// The JSON object MSBuild prints for -getProperty/-getItem. A build prints other lines around it (NuGet's audit
    /// warnings from the implicit restore, for one), so this reads one JSON value starting at the first line that
    /// opens an object and parses as one.
    /// </summary>
    public static JsonDocument ParseJson(string output)
    {
        for (var start = JsonStart(output); start >= 0; start = JsonStart(output, start + 1))
        {
            try
            {
                var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(output.Substring(start)));
                return JsonDocument.ParseValue(ref reader);
            }
            catch (JsonException)
            {
                // A line that only looked like the start of the object; try the next one.
            }
        }

        throw new JsonException("MSBuild printed no JSON object.");
    }

    private static int JsonStart(string output, int from = 0)
    {
        for (var index = from; index < output.Length; index = output.IndexOf('\n', index) is var next and >= 0 ? next + 1 : output.Length)
        {
            if (output[index] == '{')
            {
                return index;
            }
        }

        return -1;
    }

    public static string Tail(string text)
    {
        var lines = text.Split('\n').Where(l => l.Trim().Length > 0).ToList();
        return string.Join("\n", lines.Skip(Math.Max(0, lines.Count - 15)));
    }
}
