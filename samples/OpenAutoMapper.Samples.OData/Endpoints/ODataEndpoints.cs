using OpenAutoMapper.OData;
using OpenAutoMapper.Samples.OData.Data;
using OpenAutoMapper.Sql.Postgres;

namespace OpenAutoMapper.Samples.OData.Endpoints;

// What a developer writes (PLAN-odata.md §4): per entity set, the request composed around a base query, and the child
// source of each navigation it may expand or filter through any/all, with its keys (used only when the request names
// it). A navigation of another view model (for nested $expand) names its type in the lambda.
public static partial class ODataEndpoints
{
    public static void MapPostgres(ODataServiceBuilder odata)
    {
        odata.MapEntitySet<OrderDto, PostgresSession>("Orders", (q, s, user) =>
        {
            var tenant = user.TenantId();
            return q.ApplyTo(OrderData.Orders(s, tenant))
                    .Expand(o => o.Lines, OrderData.Lines(s, tenant), o => o.Id, l => l.OrderId)
                    .Expand(o => o.Customer, CustomerData.Customers(s, tenant), o => o.CustomerId, c => c.Id)
                    .Expand((OrderLineDto l) => l.ProductDetails, ProductData.Products(s), l => l.ProductId, p => p.Id)
                    .Expand((CustomerDto c) => c.Orders, OrderData.Orders(s, tenant), c => c.Id, o => o.CustomerId);
        });
        odata.MapEntitySet<OrderLineDto, PostgresSession>("OrderLines", (q, s, user) =>
            q.ApplyTo(OrderData.Lines(s, user.TenantId())).Expand(l => l.ProductDetails, ProductData.Products(s), l => l.ProductId, p => p.Id));
        odata.MapEntitySet<CustomerDto, PostgresSession>("Customers", (q, s, user) =>
        {
            var tenant = user.TenantId();
            return q.ApplyTo(CustomerData.Customers(s, tenant))
                    .Expand(c => c.Orders, OrderData.Orders(s, tenant), c => c.Id, o => o.CustomerId)
                    .Expand((OrderDto o) => o.Lines, OrderData.Lines(s, tenant), o => o.Id, l => l.OrderId);
        });
        odata.MapEntitySet<ProductDto, PostgresSession>("Products", (q, s, _) => q.ApplyTo(ProductData.Products(s)));
    }
}
