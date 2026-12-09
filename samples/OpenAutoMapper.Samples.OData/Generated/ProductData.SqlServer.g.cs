// STAND-IN: replaced by generator output at integration.
// The [Sql] declaration it replaces (the catalog, global, read through a CTE):
//     [Sql("WITH priced AS (SELECT id, name, category, list_price FROM dbo.products) SELECT p.id, p.name, p.category, p.list_price FROM priced p")]
//     public static partial SqlSource<ProductDto> Products(SqlServerSession session);
// SQL Server can't nest a CTE in a derived table, so the generator hoists the WITH list into Description.With, and the
// columns it reads through the CTE have no store type and count as nullable.

using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.SqlServer;

namespace OpenAutoMapper.Samples.OData.Data;

public static partial class ProductData
{
    private static readonly SqlSourceDescription _msProducts = new(
        "OpenAutoMapper.Samples.OData.Data.ProductData.Products",
        new SqlTemplate(["SELECT p.id, p.name, p.category, p.list_price FROM priced p"], []),
        [
            new SqlColumn("Id", "id", "", true),
            new SqlColumn("Name", "name", "", true),
            new SqlColumn("Category", "category", "", true),
            new SqlColumn("ListPrice", "list_price", "", true),
        ],
        parameterCount: 0,
        with: new SqlTemplate(["priced AS (SELECT id, name, category, list_price FROM dbo.products)"], []));

    public static SqlSource<ProductDto> Products(SqlServerSession session) => new(session, SqlServerDialect.Instance, _msProducts, []);
}
