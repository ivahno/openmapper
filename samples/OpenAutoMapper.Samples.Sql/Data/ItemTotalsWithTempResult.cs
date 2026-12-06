// Scaffolded by oam sql scaffold. Edit freely; scaffolding again with --force overwrites this file.
namespace OpenAutoMapper.Samples.Sql.Data;

/// <summary>A row of the result of procedure [dbo].[ItemTotalsWithTemp].</summary>
/// <remarks>Use: [Sql("EXEC [dbo].[ItemTotalsWithTemp];")] static partial Task&lt;IReadOnlyList&lt;ItemTotalsWithTempResult&gt;&gt; ItemTotalsWithTempAsync(ISqlSession session, CancellationToken cancellationToken);</remarks>
public sealed record ItemTotalsWithTempResult(string Sku, decimal Total);
