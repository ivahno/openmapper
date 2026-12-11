using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace OpenAutoMapper.Samples.Sql;

/// <summary>
/// Creates the sample database from the synthetic schema and marks it as a disposable fixture. It recreates only a
/// database it created before (one carrying the oam.fixture marker); any other database is left alone.
/// </summary>
internal static partial class Setup
{
    private static readonly string[] _systemDatabases = ["master", "model", "msdb", "tempdb"];

    public static async Task RunAsync(string connectionString, CancellationToken cancellationToken)
    {
        var database = new SqlConnectionStringBuilder(connectionString).InitialCatalog;
        if (string.IsNullOrWhiteSpace(database) || _systemDatabases.Contains(database, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Refusing to set up '{database}': name a database of its own in Initial Catalog.");
        }

        var quoted = "[" + database.Replace("]", "]]", StringComparison.Ordinal) + "]";
        var master = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" }.ConnectionString;
        await using (var connection = await OpenWithRetryAsync(master, cancellationToken))
        {
            await using var exists = connection.CreateCommand();
            exists.CommandText = "SELECT DB_ID(@name);";
            exists.Parameters.AddWithValue("@name", database);
            if (await exists.ExecuteScalarAsync(cancellationToken) is not (null or DBNull))
            {
                await using var marker = connection.CreateCommand();
                // nosemgrep: csharp-sqli -- the only interpolated value is the database name, bracket-quoted with ] doubled (QUOTENAME)
                marker.CommandText = $"SELECT CONVERT(nvarchar(100), value) FROM {quoted}.sys.extended_properties WHERE class = 0 AND name = N'oam.fixture';";
                if (await marker.ExecuteScalarAsync(cancellationToken) is not "1")
                {
                    throw new InvalidOperationException($"Refusing to recreate '{database}': it exists and is not a fixture (no oam.fixture marker). Setup only replaces a database it created.");
                }

                await ExecuteAsync(connection, $"ALTER DATABASE {quoted} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {quoted};", cancellationToken);
            }

            await ExecuteAsync(connection, $"CREATE DATABASE {quoted};", cancellationToken);
        }

        await using var sample = new SqlConnection(connectionString);
        await sample.OpenAsync(cancellationToken);
        using var stream = typeof(Setup).Assembly.GetManifestResourceStream("schema.sql")!;
        using var reader = new StreamReader(stream);
        foreach (var batch in BatchSeparator().Split(await reader.ReadToEndAsync(cancellationToken)).Where(b => b.Trim().Length > 0))
        {
            await ExecuteAsync(sample, batch, cancellationToken);
        }

        await ExecuteAsync(sample, "EXEC sys.sp_addextendedproperty @name = N'oam.fixture', @value = N'1';", cancellationToken);
        Console.WriteLine($"Database {database} created and marked as a fixture.");
    }

    private static async Task<SqlConnection> OpenWithRetryAsync(string connectionString, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var connection = new SqlConnection(connectionString);
            try
            {
                await connection.OpenAsync(cancellationToken);
                return connection;
            }
            catch (SqlException) when (attempt < 60)
            {
                await connection.DisposeAsync();
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            }
        }
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        // nosemgrep: csharp-sqli -- runs the sample's own schema script and its bracket-quoted DDL; no input reaches it
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    [GeneratedRegex(@"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex BatchSeparator();
}
