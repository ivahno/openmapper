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
// makes them absolute (behind a proxy). AllowedHosts (appsettings.json) also turns away requests for other hosts.
var serviceRoot = builder.Configuration["OData:ServiceRoot"] is { Length: > 0 } root ? new Uri(root) : null;
#if SQLSERVER
IEndpointConventionBuilder odata = provider == "sqlserver" ? app.MapSqlServer(serviceRoot) : app.MapPostgres(serviceRoot);
#else
IEndpointConventionBuilder odata = app.MapPostgres(serviceRoot);
#endif
if (authEnabled)
{
    odata.RequireAuthorization(Auth.TenantPolicy);   // every endpoint of the service, $metadata included
}

app.Run();
