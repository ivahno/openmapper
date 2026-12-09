using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Extensions;
using Microsoft.AspNetCore.OData.Query;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using Microsoft.OData.UriParser;
using OpenAutoMapper.Benchmarks.OData.Comparison.Data;

namespace OpenAutoMapper.Benchmarks.OData.Comparison.Controllers;

// One controller per entity set, the documented Microsoft.AspNetCore.OData way: [EnableQuery] composes the request's
// query options over the IQueryable the action returns (and serves /$count, $apply and @odata.nextLink). The action
// sets the request's tenant on the context first (AppDb's query filters), then projects to the view model
// (Data/Projections.cs).
// Limits as the sample's ODataLimits defaults: page size 100, $top at most 100, expansion depth 2; and 5 $orderby keys
// (no URL of the benchmark orders by more than one).

public sealed class OrdersController(AppDb db) : TenantODataController(db)
{
    private static readonly HashSet<string> _all = ["Customer", "Customer/Orders", "Lines", "Lines/ProductDetails"];

    [EnableQuery(PageSize = 100, MaxTop = 100, MaxExpansionDepth = 2, MaxOrderByNodeCount = 5)]
    public ActionResult<IQueryable<OrderDto>> Get() => Query(db => Projections.Orders(db, NavigationsOf<OrderDto>(_all)));
}

public sealed class OrderLinesController(AppDb db) : TenantODataController(db)
{
    private static readonly HashSet<string> _all = ["ProductDetails"];

    [EnableQuery(PageSize = 100, MaxTop = 100, MaxExpansionDepth = 2, MaxOrderByNodeCount = 5)]
    public ActionResult<IQueryable<OrderLineDto>> Get() => Query(db => Projections.OrderLines(db, NavigationsOf<OrderLineDto>(_all)));
}

public sealed class CustomersController(AppDb db) : TenantODataController(db)
{
    private static readonly HashSet<string> _all = ["Orders", "Orders/Lines"];

    [EnableQuery(PageSize = 100, MaxTop = 100, MaxExpansionDepth = 2, MaxOrderByNodeCount = 5)]
    public ActionResult<IQueryable<CustomerDto>> Get() => Query(db => Projections.Customers(db, NavigationsOf<CustomerDto>(_all)));
}

public sealed class ProductsController(AppDb db) : ODataController
{
    [EnableQuery(PageSize = 100, MaxTop = 100, MaxExpansionDepth = 2, MaxOrderByNodeCount = 5)]
    public IQueryable<ProductDto> Get() => Projections.Products(db);   // the global catalog: no tenant, as in the sample
}

public abstract class TenantODataController(AppDb db) : ODataController
{
    /// <summary>
    /// The entity set's query for the tenant of the X-Tenant header (the sample's development mode, Auth:Enabled=false: a
    /// positive integer), which AppDb's query filters apply; or 400. Returned as ActionResult&lt;IQueryable&lt;T&gt;&gt;, so
    /// the OData formatter writes it.
    /// </summary>
    protected ActionResult<IQueryable<T>> Query<T>(Func<AppDb, IQueryable<T>> query)
    {
        if (Request.Headers["X-Tenant"] is not [{ } value]
            || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var tenant) || tenant <= 0)
        {
            return new BadRequestObjectResult("No tenant: send the X-Tenant header.");
        }

        db.TenantId = tenant;
        return new ActionResult<IQueryable<T>>(query(db));
    }

    /// <summary>
    /// The navigations to project: the paths $expand names; every navigation when $filter, $orderby or $apply goes
    /// through one (any/all, a member of a single navigation). The query options are parsed here only when the query
    /// string can name a navigation at all (an expand option or a path separator).
    /// </summary>
    protected Navigations NavigationsOf<T>(HashSet<string> all)
    {
        var raw = Uri.UnescapeDataString(Request.QueryString.Value ?? "");
        if (!raw.Contains("expand", StringComparison.OrdinalIgnoreCase) && !raw.Contains('/', StringComparison.Ordinal))
        {
            return Navigations.None;
        }

        var feature = HttpContext.ODataFeature();
        var options = new ODataQueryOptions<T>(new ODataQueryContext(feature.Model, typeof(T), feature.Path), Request);
        foreach (var text in new[] { options.RawValues.Filter, options.RawValues.OrderBy, options.RawValues.Apply })
        {
            if (text is not null && all.Any(path => text.Contains(path.Split('/')[0] + "/", StringComparison.Ordinal)))
            {
                return new Navigations(all);
            }
        }

        var paths = new HashSet<string>();
        if (options.SelectExpand?.SelectExpandClause is { } clause)
        {
            Collect(clause, "", paths);
        }

        return new Navigations(paths);
    }

    private static void Collect(SelectExpandClause clause, string prefix, HashSet<string> into)
    {
        foreach (var item in clause.SelectedItems)
        {
            if (item is ExpandedNavigationSelectItem { PathToNavigationProperty.LastSegment: NavigationPropertySegment segment } expanded)
            {
                var path = prefix + segment.NavigationProperty.Name;
                into.Add(path);
                Collect(expanded.SelectAndExpand, path + "/", into);
            }
        }
    }
}
