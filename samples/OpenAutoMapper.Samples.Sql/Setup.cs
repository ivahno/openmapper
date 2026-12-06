using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace OpenAutoMapper.Samples.Sql;

/// <summary>Creates the sample database from the synthetic schema and marks it as a disposable fixture.</summary>
internal static partial class Setup
{
    public static async Task RunAsync(string connectionString, CancellationToken cancellationToken)
    {
        var database = new SqlConnectionStringBuilder(connectionString).InitialCatalog;
        var master = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" }.ConnectionString;
        await using (var connection = await OpenWithRetryAsync(master, cancellationToken))
        {
            await ExecuteAsync(connection, $"IF DB_ID(N'{database}') IS NOT NULL BEGIN ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]; END; CREATE DATABASE [{database}];", cancellationToken);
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
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    [GeneratedRegex(@"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex BatchSeparator();
}
