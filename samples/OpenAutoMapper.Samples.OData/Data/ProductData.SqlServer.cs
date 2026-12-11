using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.SqlServer;

namespace OpenAutoMapper.Samples.OData.Data;

public static partial class ProductData
{
    /// <summary>The catalog, global (no tenant), read through a derived table.</summary>
    [Sql("SELECT p.id, p.name, p.category, p.list_price FROM (SELECT id, name, category, list_price FROM dbo.products) p")]
    public static partial SqlSource<ProductDto> Products(SqlServerSession session);
}
