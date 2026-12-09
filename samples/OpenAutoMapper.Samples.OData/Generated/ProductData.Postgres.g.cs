// STAND-IN: replaced by generator output at integration.
// The [Sql] declaration it replaces: the catalog, global (no parameters), read through a CTE, which PostgreSQL can nest in
// the composed derived table as written.
//     [Sql("WITH priced AS (SELECT id, name, category, list_price FROM products) SELECT p.id, p.name, p.category, p.list_price FROM priced p")]
//     public static partial SqlSource<ProductDto> Products(PostgresSession session);

using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.Postgres;

namespace OpenAutoMapper.Samples.OData.Data;

public static partial class ProductData
{
    private static readonly SqlSourceDescription _pgProducts = new(
        "OpenAutoMapper.Samples.OData.Data.ProductData.Products",
        new SqlTemplate(["WITH priced AS (SELECT id, name, category, list_price FROM products) SELECT p.id, p.name, p.category, p.list_price FROM priced p"], []),
        [
            new SqlColumn("Id", "id", "bigint", false),
            new SqlColumn("Name", "name", "character varying", false),
            new SqlColumn("Category", "category", "character varying", true),
            new SqlColumn("ListPrice", "list_price", "numeric", false),
        ],
        parameterCount: 0);

    public static SqlSource<ProductDto> Products(PostgresSession session) => new(session, PostgresDialect.Instance, _pgProducts, []);
}
