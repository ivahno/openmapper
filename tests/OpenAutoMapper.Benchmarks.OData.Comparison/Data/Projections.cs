using System.Collections.Concurrent;
using System.Linq.Expressions;

namespace OpenAutoMapper.Benchmarks.OData.Comparison.Data;

// The base query of each entity set, as the sample's SQL sources define it, projected to the view models with Select.
// The tenant rule is AppDb's query filters: orders and lines of the tenant; customers with an order in the tenant; the
// product catalog is global. Navigations are projected to expansion depth 2 (the sample's MaxExpansionDepth), and only
// when the request uses them: a full projection would load every order's lines and customer on a plain $top=10 (the
// AutoMapper ExplicitExpansion pattern; see Navigations.Keep). The projections are static, so a request does not build
// an expression tree of its own.
public static class Projections
{
    public static IQueryable<OrderDto> Orders(AppDb db, Navigations nav) => db.Orders.Select(nav.Keep(_orderToDto));

    public static IQueryable<OrderLineDto> OrderLines(AppDb db, Navigations nav) => db.OrderLines.Select(nav.Keep(_orderLineToDto));

    public static IQueryable<CustomerDto> Customers(AppDb db, Navigations nav) => db.Customers.Where(c => c.Orders.Any()).Select(nav.Keep(_customerToDto));

    public static IQueryable<ProductDto> Products(AppDb db) => db.Products.Select(_productToDto);

    private static readonly Expression<Func<Product, ProductDto>> _productToDto =
        p => new ProductDto { Id = p.Id, Name = p.Name, Category = p.Category, ListPrice = p.ListPrice };

    private static readonly Expression<Func<Order, OrderDto>> _orderToDto = o => new OrderDto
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
        Priority = o.Priority,
        CustomerId = o.CustomerId,
        CustomerName = o.Customer.Name,
        CustomerCountry = o.Customer.Country,
        Note = o.Note,
        Customer = new CustomerDto
        {
            Id = o.Customer.Id,
            Name = o.Customer.Name,
            Country = o.Customer.Country,
            Orders = o.Customer.Orders.Select(x => new OrderDto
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
                Priority = x.Priority,
                CustomerId = x.CustomerId,
                CustomerName = x.Customer.Name,
                CustomerCountry = x.Customer.Country,
                Note = x.Note,
            }).ToList(),
        },
        Lines = o.Lines.Select(l => new OrderLineDto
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
    };

    private static readonly Expression<Func<OrderLine, OrderLineDto>> _orderLineToDto = l => new OrderLineDto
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
    };

    private static readonly Expression<Func<Customer, CustomerDto>> _customerToDto = c => new CustomerDto
    {
        Id = c.Id,
        Name = c.Name,
        Country = c.Country,
        Orders = c.Orders.Select(o => new OrderDto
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
            Priority = o.Priority,
            CustomerId = o.CustomerId,
            CustomerName = o.Customer.Name,
            CustomerCountry = o.Customer.Country,
            Note = o.Note,
            Lines = o.Lines.Select(l => new OrderLineDto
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
    };
}

/// <summary>
/// The navigation paths a request uses ("Lines", "Lines/ProductDetails", "Customer/Orders"): those its $expand names,
/// and those its $filter, $orderby or $apply reach through (any/all, a single navigation's members).
/// </summary>
public sealed class Navigations
{
    public static Navigations None { get; } = new([]);

    private static readonly HashSet<Type> _viewModels = [typeof(OrderDto), typeof(OrderLineDto), typeof(CustomerDto), typeof(ProductDto)];
    private static readonly ConcurrentDictionary<(LambdaExpression, string), LambdaExpression> _pruned = new();

    private readonly HashSet<string> _paths;
    private readonly string _key;

    public Navigations(IEnumerable<string> paths)
    {
        _paths = [.. paths];
        _key = string.Join('|', _paths.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// The projection without the member bindings of navigations the request does not use (they keep their defaults),
    /// built once per projection and set of paths.
    /// </summary>
    public Expression<Func<TSource, TDest>> Keep<TSource, TDest>(Expression<Func<TSource, TDest>> projection) =>
        (Expression<Func<TSource, TDest>>)_pruned.GetOrAdd((projection, _key), static (k, paths) => (LambdaExpression)new Pruner(paths).Visit(k.Item1), _paths);

    private sealed class Pruner(HashSet<string> paths) : ExpressionVisitor
    {
        private string _prefix = "";

        protected override Expression VisitMemberInit(MemberInitExpression node)
        {
            if (!_viewModels.Contains(node.Type))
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
            _viewModels.Contains(type) || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>) && _viewModels.Contains(type.GetGenericArguments()[0]));
    }
}
