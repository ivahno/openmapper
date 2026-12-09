using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Postgres;

namespace OpenAutoMapper.Samples.OData.Data;

public static partial class ProductData
{
    /// <summary>The catalog, global (no tenant), read through a CTE: PostgreSQL nests it in the composed query as written.</summary>
    [Sql("WITH priced AS (SELECT id, name, category, list_price FROM products) SELECT p.id, p.name, p.category, p.list_price FROM priced p")]
    public static partial SqlSource<ProductDto> Products(PostgresSession session);
}
