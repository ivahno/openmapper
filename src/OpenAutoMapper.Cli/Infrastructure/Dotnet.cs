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

    /// <summary>Runs dotnet with -getProperty/-getItem switches, reading clean JSON from -getResultOutputFile when MSBuild writes it (falling back to stdout for test fakes).</summary>
    public static async Task<(ProcessResult Result, string Output)> RunForResultAsync(ProcessRunner run, IReadOnlyList<string> arguments, string workingDirectory, CancellationToken cancellationToken)
    {
        var resultFile = Path.Combine(Path.GetTempPath(), $"oam-msbuild-{Guid.NewGuid():N}.json");
        var withFile = new List<string>(arguments.Count + 1);
        withFile.AddRange(arguments);
        withFile.Add("-getResultOutputFile:" + resultFile);
        try
        {
            var result = await run("dotnet", withFile, workingDirectory, cancellationToken).ConfigureAwait(false);
            if (result.ExitCode == 0 && File.Exists(resultFile))
            {
                var content = await File.ReadAllTextAsync(resultFile, cancellationToken).ConfigureAwait(false);
                if (content.Length > 0)
                {
                    return (result, content);
                }
            }

            return (result, result.Output);
        }
        finally
        {
            try
            {
                File.Delete(resultFile);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>Runs dotnet with -getProperty switches and returns the properties it printed.</summary>
    public static async Task<IReadOnlyDictionary<string, string>> PropertiesAsync(ProcessRunner run, IReadOnlyList<string> arguments, string project, string what, CancellationToken cancellationToken)
    {
        var (result, output) = await RunForResultAsync(run, arguments, Path.GetDirectoryName(Path.GetFullPath(project))!, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new CliException($"Can't {what} {Path.GetFileName(project)}:\n{Tail(result.Output + result.Error)}");
        }

        // MSBuild prints JSON for several -getProperty switches, but the bare value for one.
        var requested = arguments.Where(a => a.StartsWith("-getProperty:", StringComparison.Ordinal)).Select(a => a.Substring("-getProperty:".Length)).ToList();
        if (requested.Count == 1 && !arguments.Any(a => a.StartsWith("-getItem:", StringComparison.Ordinal)) && JsonStart(output) < 0)
        {
            // The value is the last line: anything before it is the build's own output (warnings).
            var lines = output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            return new Dictionary<string, string>(StringComparer.Ordinal) { [requested[0]] = lines.Count == 0 ? "" : lines[^1] };
        }

        try
        {
            using var json = ParseJson(output);
            var properties = json.RootElement.TryGetProperty("Properties", out var p) ? p : json.RootElement;
            return properties.EnumerateObject().ToDictionary(e => e.Name, e => e.Value.GetString() ?? "", StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            throw new CliException($"Can't {what} {Path.GetFileName(project)}; MSBuild printed:\n{Tail(output)}");
        }
    }

    /// <summary>
    /// The JSON object MSBuild prints for -getProperty/-getItem. A build may print other lines around it (NuGet audit
    /// warnings from the implicit restore, or a logger line that happens to be valid JSON), so this prefers the last
    /// top-level JSON object carrying MSBuild's "Properties" or "Items" keys, falling back to the last valid JSON object.
    /// </summary>
    public static JsonDocument ParseJson(string output)
    {
        JsonDocument? fallback = null;
        JsonDocument? preferred = null;
        for (var start = JsonStart(output); start >= 0; start = JsonStart(output, start + 1))
        {
            try
            {
                var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(output.Substring(start)));
                var parsed = JsonDocument.ParseValue(ref reader);
                if (parsed.RootElement.ValueKind == JsonValueKind.Object
                    && (parsed.RootElement.TryGetProperty("Properties", out _) || parsed.RootElement.TryGetProperty("Items", out _)))
                {
                    preferred?.Dispose();
                    preferred = parsed;
                }
                else
                {
                    fallback?.Dispose();
                    fallback = parsed;
                }
            }
            catch (JsonException)
            {
                // A line that only looked like the start of the object; try the next one.
            }
        }

        if (preferred is not null)
        {
            fallback?.Dispose();
            return preferred;
        }

        if (fallback is not null)
        {
            return fallback;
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
        var lines = text.ReplaceLineEndings("\n").Split('\n').Where(l => l.Trim().Length > 0).ToList();
        return string.Join("\n", lines.Skip(Math.Max(0, lines.Count - 15)));
    }
}
