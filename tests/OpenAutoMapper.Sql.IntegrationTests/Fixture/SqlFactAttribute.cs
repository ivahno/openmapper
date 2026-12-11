using System;
using Xunit;

namespace OpenAutoMapper.Sql.IntegrationTests.Fixture;

/// <summary>
/// A fact that runs only on the SQL integration lane (OAM_SQL_INTEGRATION=1, Docker available).
/// Elsewhere it is skipped with the reason below, so the regular matrix stays green without Docker.
/// The lane itself fails when no SQL integration test ran (eng/assert-tests-ran.py).
/// </summary>
public sealed class SqlFactAttribute : FactAttribute
{
    public const string EnvironmentVariable = "OAM_SQL_INTEGRATION";

    public SqlFactAttribute()
    {
        if (!IsEnabled)
        {
            Skip = $"SQL integration tests run only with {EnvironmentVariable}=1, and Docker or {SqlServerFixture.ServerEnvironmentVariable}.";
        }
    }

    public static bool IsEnabled =>
        string.Equals(Environment.GetEnvironmentVariable(EnvironmentVariable), "1", StringComparison.Ordinal);
}
