namespace OpenAutoMapper.Cli.Infrastructure;

internal static class Projects
{
    /// <summary>The .csproj at <paramref name="path"/> (a file, or a directory with exactly one).</summary>
    public static string File(string path)
    {
        if (System.IO.File.Exists(path))
        {
            return path;
        }

        if (Directory.Exists(path))
        {
            var files = Directory.GetFiles(path, "*.csproj");
            return files.Length == 1
                ? files[0]
                : throw new CliException(files.Length == 0 ? $"No .csproj in {path}." : $"More than one .csproj in {path}; name one.");
        }

        throw new CliException($"No project at {path}.");
    }
}
