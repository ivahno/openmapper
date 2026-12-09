// Microsoft.AspNetCore.OData + EF Core over the OData sample's database: the baseline of docs/odata-benchmarks.md.
using Microsoft.AspNetCore.OData;
using Microsoft.EntityFrameworkCore;
using Microsoft.OData.ModelBuilder;
using OpenAutoMapper.Benchmarks.OData.Comparison;
using OpenAutoMapper.Benchmarks.OData.Comparison.Data;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("postgres")
    ?? throw new InvalidOperationException("Set ConnectionStrings__postgres.");

builder.Services.AddDbContextPool<AppDb>(o => o
    .UseNpgsql(connectionString)
    .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking));

builder.Services.AddControllers().AddOData(o =>
{
    o.AddRouteComponents("odata", EdmModel())
     .Select().Filter().OrderBy().Expand().Count().SetMaxTop(100);
    o.TimeZone = TimeZoneInfo.Utc;   // DateTime (ShippedAt) is written as UTC, as the sample writes it
});

var app = builder.Build();
app.MapControllers();
app.Run();

static Microsoft.OData.Edm.IEdmModel EdmModel()
{
    var model = new ODataConventionModelBuilder();
    model.EntitySet<OrderDto>("Orders");
    model.EntitySet<OrderLineDto>("OrderLines");
    model.EntitySet<CustomerDto>("Customers");
    model.EntitySet<ProductDto>("Products");
    return model.GetEdmModel();
}
