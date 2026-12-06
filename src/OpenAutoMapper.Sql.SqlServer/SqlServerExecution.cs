#nullable enable

using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace OpenAutoMapper.Sql.SqlServer;

/// <summary>SQL Server-specific execution helpers for generated methods.</summary>
public static class SqlServerExecution
{
    /// <summary>
    /// Rows affected by the last statement, read with <c>SELECT @@ROWCOUNT</c> after it. Unlike
    /// <c>ExecuteNonQuery</c>'s return value, this works under <c>SET NOCOUNT ON</c> (which makes it -1).
    /// </summary>
    public static async Task<int> RowCountAsync(SqlCommand command, CancellationToken cancellationToken)
    {
        command.CommandText += "\nSELECT @@ROWCOUNT;";
        return await SqlExecution.ScalarAsync<int>(command, cancellationToken).ConfigureAwait(false);
    }
}
