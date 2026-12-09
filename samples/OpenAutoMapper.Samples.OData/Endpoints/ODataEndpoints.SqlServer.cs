using OpenAutoMapper.OData;
using OpenAutoMapper.Samples.OData.Data;
using OpenAutoMapper.Sql.SqlServer;

namespace OpenAutoMapper.Samples.OData.Endpoints;

// The same entity sets over SQL Server (only the session type differs).
public static partial class ODataEndpoints
{
    public static void MapSqlServer(ODataServiceBuilder odata)
    {
        odata.MapEntitySet<OrderDto, SqlServerSession>("Orders", (q, s, user) =>
        {
            var tenant = user.TenantId();
            return q.ApplyTo(OrderData.Orders(s, tenant))
                    .Expand(o => o.Lines, OrderData.Lines(s, tenant), o => o.Id, l => l.OrderId)
                    .Expand(o => o.Customer, CustomerData.Customers(s, tenant), o => o.CustomerId, c => c.Id)
                    .Expand((OrderLineDto l) => l.ProductDetails, ProductData.Products(s), l => l.ProductId, p => p.Id)
                    .Expand((CustomerDto c) => c.Orders, OrderData.Orders(s, tenant), c => c.Id, o => o.CustomerId);
        });
        odata.MapEntitySet<OrderLineDto, SqlServerSession>("OrderLines", (q, s, user) =>
            q.ApplyTo(OrderData.Lines(s, user.TenantId())).Expand(l => l.ProductDetails, ProductData.Products(s), l => l.ProductId, p => p.Id));
        odata.MapEntitySet<CustomerDto, SqlServerSession>("Customers", (q, s, user) =>
        {
            var tenant = user.TenantId();
            return q.ApplyTo(CustomerData.Customers(s, tenant))
                    .Expand(c => c.Orders, OrderData.Orders(s, tenant), c => c.Id, o => o.CustomerId)
                    .Expand((OrderDto o) => o.Lines, OrderData.Lines(s, tenant), o => o.Id, l => l.OrderId);
        });
        odata.MapEntitySet<ProductDto, SqlServerSession>("Products", (q, s, _) => q.ApplyTo(ProductData.Products(s)));
    }
}
