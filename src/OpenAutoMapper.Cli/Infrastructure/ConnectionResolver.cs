using System.Text.Json;
using System.Xml.Linq;

namespace OpenAutoMapper.Cli.Infrastructure;

internal sealed record ConnectionOptions(string? Environment, string? Project, string? Name, string? Explicit);

/// <summary>
/// Finds the connection string like dotnet ef does, without building: an environment variable
/// (--connection-env), the project's configuration (--project with --connection-name: appsettings.json,
/// appsettings.Development.json, user secrets, ConnectionStrings__name environment variables, later wins), or an
/// explicit --connection (discouraged: shell history). Every value found is registered with the redactor.
/// </summary>
internal static class ConnectionResolver
{
    public static string Resolve(ConnectionOptions options, Redactor redactor, TextWriter error, Func<string, string?> environment, string? userSecretsRoot = null)
    {
        var sources = new[] { options.Environment is not null, options.Project is not null || options.Name is not null, options.Explicit is not null }.Count(s => s);
        if (sources != 1)
        {
            throw new CliException("Give the connection one way: --connection-env <VAR>, or --project <path> with --connection-name <name>, or --connection (discouraged).");
        }

        string? value;
        if (options.Environment is not null)
        {
            value = environment(options.Environment);
            if (string.IsNullOrEmpty(value))
            {
                throw new CliException($"The environment variable {options.Environment} is not set.");
            }
        }
        else if (options.Explicit is not null)
        {
            error.WriteLine("warning: --connection puts the connection string in your shell history; prefer --connection-env or --project with --connection-name.");
            value = options.Explicit;
        }
        else
        {
            if (options.Project is null || options.Name is null)
            {
                throw new CliException("--project and --connection-name go together.");
            }

            value = FromProject(options.Project, options.Name, environment, userSecretsRoot ?? DefaultUserSecretsRoot(environment), redactor);
        }

        redactor.AddConnectionString(value);
        return value;
    }

    private static string FromProject(string project, string name, Func<string, string?> environment, string userSecretsRoot, Redactor redactor)
    {
        var file = Projects.File(project);
        var directory = Path.GetDirectoryName(Path.GetFullPath(file))!;
        string? value = null;
        foreach (var settings in new[] { "appsettings.json", "appsettings.Development.json" })
        {
            var path = Path.Combine(directory, settings);
            if (File.Exists(path) && Find(path, name, redactor) is { } found)
            {
                value = found;
            }
        }

        var secretsId = XDocument.Load(file).Descendants().FirstOrDefault(e => e.Name.LocalName == "UserSecretsId")?.Value.Trim();
        if (!string.IsNullOrEmpty(secretsId))
        {
            if (secretsId.IndexOfAny(['/', '\\']) >= 0 || secretsId.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(secretsId))
            {
                throw new CliException($"Invalid UserSecretsId in {Path.GetFileName(file)}.");
            }

            var secrets = Path.Combine(userSecretsRoot, secretsId, "secrets.json");
            if (File.Exists(secrets) && Find(secrets, name, redactor) is { } found)
            {
                value = found;
            }
        }

        if (environment("ConnectionStrings__" + name) is { Length: > 0 } fromEnvironment)
        {
            value = fromEnvironment;
        }

        return value ?? throw new CliException($"No connection string '{name}' in {Path.GetFileName(file)}'s appsettings, user secrets or ConnectionStrings__{name}.");
    }

    /// <summary>ConnectionStrings:name, nested or as a flat "ConnectionStrings:name" key (user secrets).</summary>
    private static string? Find(string path, string name, Redactor redactor)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = document.RootElement;
        string? value = null;
        if (root.TryGetProperty("ConnectionStrings", out var section) && section.ValueKind == JsonValueKind.Object && section.TryGetProperty(name, out var nested))
        {
            value = nested.GetString();
        }

        if (root.TryGetProperty("ConnectionStrings:" + name, out var flat))
        {
            value = flat.GetString();
        }

        redactor.AddConnectionString(value);
        return value;
    }

    private static string DefaultUserSecretsRoot(Func<string, string?> environment) =>
        OperatingSystem.IsWindows()
            ? Path.Combine(environment("APPDATA") ?? "", "Microsoft", "UserSecrets")
            : Path.Combine(environment("HOME") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".microsoft", "usersecrets");
}

/// <summary>An error for the user, printed without a stack trace (exit code 2).</summary>
internal sealed class CliException(string message) : Exception(message)
{
}
