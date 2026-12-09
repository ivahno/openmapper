using System.Linq.Expressions;

namespace OpenAutoMapper.Benchmarks.OData.Comparison.Data;

// The base query of each entity set, as the sample's SQL sources define it, projected to the view models with Select.
// Tenant rule (as the sample): orders and lines of the tenant; customers with an order in the tenant; the product
// catalog is global. Navigations are projected to expansion depth 2 (the sample's MaxExpansionDepth), and only when the
// request names them: a full projection would load every order's lines and customer on a plain $top=10 (the
// AutoMapper ExplicitExpansion pattern; see Navigations.Keep).
public static class Projections
{
    public static IQueryable<OrderDto> Orders(AppDb db, int tenant, Navigations nav) =>
        db.Orders.Where(o => o.TenantId == tenant).Select(nav.Keep<Order, OrderDto>(o => new OrderDto
        {
            Id = o.Id,
            Number = o.Number,
            Total = o.Total,
            Status = o.Status,
            Tags = o.Tags,
            CreatedAt = o.CreatedAt,
            DueDate = o.DueDate,
            DeliveryTime = o.DeliveryTime,
            ShippedAt = o.ShippedAt,
            IsGift = o.IsGift,
            Weight = o.Weight,
            Rating = o.Rating,
            ExternalId = o.ExternalId,
            Channel = o.Channel,
            CustomerId = o.CustomerId,
            CustomerName = o.Customer.Name,
            CustomerCountry = o.Customer.Country,
            Note = o.Note,
            Customer = new CustomerDto
            {
                Id = o.Customer.Id,
                Name = o.Customer.Name,
                Country = o.Customer.Country,
                Orders = o.Customer.Orders.Where(x => x.TenantId == tenant).Select(x => new OrderDto
                {
                    Id = x.Id,
                    Number = x.Number,
                    Total = x.Total,
                    Status = x.Status,
                    Tags = x.Tags,
                    CreatedAt = x.CreatedAt,
                    DueDate = x.DueDate,
                    DeliveryTime = x.DeliveryTime,
                    ShippedAt = x.ShippedAt,
                    IsGift = x.IsGift,
                    Weight = x.Weight,
                    Rating = x.Rating,
                    ExternalId = x.ExternalId,
                    Channel = x.Channel,
                    CustomerId = x.CustomerId,
                    CustomerName = x.Customer.Name,
                    CustomerCountry = x.Customer.Country,
                    Note = x.Note,
                }).ToList(),
            },
            Lines = o.Lines.Where(l => l.TenantId == tenant).Select(l => new OrderLineDto
            {
                Id = l.Id,
                OrderId = l.OrderId,
                Product = l.Product,
                Quantity = l.Quantity,
                UnitPrice = l.UnitPrice,
                ProductId = l.ProductId,
                Discount = l.Discount,
                ProductDetails = new ProductDto
                {
                    Id = l.CatalogProduct.Id,
                    Name = l.CatalogProduct.Name,
                    Category = l.CatalogProduct.Category,
                    ListPrice = l.CatalogProduct.ListPrice,
                },
            }).ToList(),
        }));

    public static IQueryable<OrderLineDto> OrderLines(AppDb db, int tenant, Navigations nav) =>
        db.OrderLines.Where(l => l.TenantId == tenant).Select(nav.Keep<OrderLine, OrderLineDto>(l => new OrderLineDto
        {
            Id = l.Id,
            OrderId = l.OrderId,
            Product = l.Product,
            Quantity = l.Quantity,
            UnitPrice = l.UnitPrice,
            ProductId = l.ProductId,
            Discount = l.Discount,
            ProductDetails = new ProductDto
            {
                Id = l.CatalogProduct.Id,
                Name = l.CatalogProduct.Name,
                Category = l.CatalogProduct.Category,
                ListPrice = l.CatalogProduct.ListPrice,
            },
        }));

    public static IQueryable<CustomerDto> Customers(AppDb db, int tenant, Navigations nav) =>
        db.Customers.Where(c => c.Orders.Any(o => o.TenantId == tenant)).Select(nav.Keep<Customer, CustomerDto>(c => new CustomerDto
        {
            Id = c.Id,
            Name = c.Name,
            Country = c.Country,
            Orders = c.Orders.Where(o => o.TenantId == tenant).Select(o => new OrderDto
            {
                Id = o.Id,
                Number = o.Number,
                Total = o.Total,
                Status = o.Status,
                Tags = o.Tags,
                CreatedAt = o.CreatedAt,
                DueDate = o.DueDate,
                DeliveryTime = o.DeliveryTime,
                ShippedAt = o.ShippedAt,
                IsGift = o.IsGift,
                Weight = o.Weight,
                Rating = o.Rating,
                ExternalId = o.ExternalId,
                Channel = o.Channel,
                CustomerId = o.CustomerId,
                CustomerName = o.Customer.Name,
                CustomerCountry = o.Customer.Country,
                Note = o.Note,
                Lines = o.Lines.Where(l => l.TenantId == tenant).Select(l => new OrderLineDto
                {
                    Id = l.Id,
                    OrderId = l.OrderId,
                    Product = l.Product,
                    Quantity = l.Quantity,
                    UnitPrice = l.UnitPrice,
                    ProductId = l.ProductId,
                    Discount = l.Discount,
                }).ToList(),
            }).ToList(),
        }));

    public static IQueryable<ProductDto> Products(AppDb db) =>
        db.Products.Select(p => new ProductDto { Id = p.Id, Name = p.Name, Category = p.Category, ListPrice = p.ListPrice });
}

/// <summary>
/// The navigation paths a request uses ("Lines", "Lines/ProductDetails", "Customer/Orders"): those its $expand names,
/// and those its $filter, $orderby or $apply reach through (any/all, a single navigation's members).
/// </summary>
public sealed class Navigations(IReadOnlySet<string> paths)
{
    public static Navigations None { get; } = new(new HashSet<string>());

    private static readonly HashSet<Type> ViewModels = [typeof(OrderDto), typeof(OrderLineDto), typeof(CustomerDto), typeof(ProductDto)];

    /// <summary>The projection without the member bindings of navigations the request does not use (they keep their defaults).</summary>
    public Expression<Func<TSource, TDest>> Keep<TSource, TDest>(Expression<Func<TSource, TDest>> projection) =>
        (Expression<Func<TSource, TDest>>)new Pruner(paths).Visit(projection);

    private sealed class Pruner(IReadOnlySet<string> paths) : ExpressionVisitor
    {
        private string _prefix = "";

        protected override Expression VisitMemberInit(MemberInitExpression node)
        {
            if (!ViewModels.Contains(node.Type))
            {
                return base.VisitMemberInit(node);
            }

            var bindings = new List<MemberBinding>(node.Bindings.Count);
            foreach (var binding in node.Bindings)
            {
                var assignment = (MemberAssignment)binding;
                if (!IsNavigation(assignment.Expression.Type))
                {
                    bindings.Add(binding);
                    continue;
                }

                var path = _prefix + binding.Member.Name;
                if (!paths.Contains(path))
                {
                    continue;
                }

                var outer = _prefix;
                _prefix = path + "/";
                bindings.Add(assignment.Update(Visit(assignment.Expression)));
                _prefix = outer;
            }

            return node.Update(node.NewExpression, bindings);
        }

        private static bool IsNavigation(Type type) =>
            ViewModels.Contains(type) || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>) && ViewModels.Contains(type.GetGenericArguments()[0]));
    }
}
