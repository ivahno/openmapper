using Xunit;

namespace OpenAutoMapper.Sql.IntegrationTests.Fixture;

/// <summary>A theory that runs only on the SQL integration lane (see <see cref="SqlFactAttribute"/>).</summary>
public sealed class SqlTheoryAttribute : TheoryAttribute
{
    public SqlTheoryAttribute()
    {
        if (!SqlFactAttribute.IsEnabled)
        {
            Skip = $"SQL integration tests run only with {SqlFactAttribute.EnvironmentVariable}=1, and Docker or {SqlServerFixture.ServerEnvironmentVariable}.";
        }
    }
}
