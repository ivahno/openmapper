// What a developer writes: a minimal API published with Native AOT (README.md).
using OpenAutoMapper.Samples.OData.Endpoints;

var builder = WebApplication.CreateSlimBuilder(args);
var provider = builder.Configuration["Database:Provider"] ?? "postgres";
var connectionString = builder.Configuration.GetConnectionString(provider)
    ?? throw new InvalidOperationException($"Set ConnectionStrings__{provider}.");

switch (provider)
{
    case "postgres": builder.Services.AddPostgresSessions(connectionString); break;
#if SQLSERVER
    case "sqlserver": builder.Services.AddSqlServerSessions(connectionString); break;
#endif
    default: throw new InvalidOperationException($"Database:Provider '{provider}' is not in this build (postgres; sqlserver needs -p:Providers=all).");
}

var authEnabled = Auth.IsEnabled(builder.Configuration);
if (authEnabled)
{
    builder.Services.AddJwtAuth(builder.Configuration);
}

var app = builder.Build();
if (authEnabled)
{
    app.UseAuthentication();
    app.UseAuthorization();
}
else
{
    app.UseTenantHeader();   // development: X-Tenant header -> tenant claim
}

// @odata.context and @odata.nextLink are path-absolute (/odata/...), never built from the Host header; OData:ServiceRoot
// makes them absolute (behind a proxy, or for clients that want absolute URLs). AllowedHosts (appsettings.json) also
// turns away requests for other hosts.
var odata = app.MapODataService("/odata");
if (builder.Configuration["OData:ServiceRoot"] is { Length: > 0 } serviceRoot)
{
    odata.ServiceRoot = new Uri(serviceRoot);
}

if (authEnabled)
{
    odata.RequireAuthorization(Auth.TenantPolicy);
}

#if SQLSERVER
if (provider == "sqlserver")
{
    ODataEndpoints.MapSqlServer(odata);
}
else
#endif
{
    ODataEndpoints.MapPostgres(odata);
}

// ToListAsync without the OData envelope (Endpoints/RowsEndpoints.cs), under the same policy as the OData service.
var rows = app.MapRows(provider);
if (authEnabled)
{
    rows.RequireAuthorization(Auth.TenantPolicy);
}

app.Run();
