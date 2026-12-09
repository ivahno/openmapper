using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.SqlServer;

namespace OpenAutoMapper.Samples.OData.Data;

public static partial class ProductData
{
    /// <summary>
    /// The catalog, global (no tenant), read through a CTE. SQL Server can't nest a CTE in a derived table, so the generator
    /// moves the WITH list in front of the composed query.
    /// </summary>
    [Sql("WITH priced AS (SELECT id, name, category, list_price FROM dbo.products) SELECT p.id, p.name, p.category, p.list_price FROM priced p")]
    public static partial SqlSource<ProductDto> Products(SqlServerSession session);
}
