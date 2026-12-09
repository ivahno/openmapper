using System.Text.Json;
using System.Text.Json.Serialization;
using OpenAutoMapper.OData;
using OpenAutoMapper.Samples.OData.Data;
using OpenAutoMapper.Sql.Postgres;

namespace OpenAutoMapper.Samples.OData.Endpoints;

// What a developer writes to use OData without its envelope (PLAN-odata.md §4 "without HTTP"): parse the query, compose
// it around the base query and materialize view models with ToListAsync (members outside $select keep their defaults),
// then serialize them as the application likes (here source-generated System.Text.Json).
public static partial class RowsEndpoints
{
    public static void MapRows(this IEndpointRouteBuilder app, string provider) =>
        app.MapGet("/rows/Orders", new RequestDelegate(async ctx =>
        {
            try
            {
                var q = ODataQuery.Parse<OrderDto>(ctx.Request.QueryString.Value);
                var rows = provider == "postgres" ? await ReadPostgresAsync(ctx, q) : await ReadSqlServerAsync(ctx, q);
                await ctx.Response.WriteAsJsonAsync(rows, RowsJson.Default.ListOrderDto, cancellationToken: ctx.RequestAborted);
            }
            catch (ODataException e)
            {
                ctx.Response.StatusCode = e.Status;
                ctx.Response.ContentType = "application/json";
                await using var w = new Utf8JsonWriter(ctx.Response.Body);
                w.WriteStartObject();
                w.WriteStartObject("error");
                w.WriteString("code", e.Code);
                w.WriteString("message", e.Message);
                w.WriteEndObject();
                w.WriteEndObject();
            }
        }));

    private static Task<List<OrderDto>> ReadPostgresAsync(HttpContext ctx, ODataQuery<OrderDto> q) =>
        q.ApplyTo(OrderData.Orders(ctx.RequestServices.GetRequiredService<PostgresSession>(), ctx.User.TenantId())).ToListAsync(ctx.RequestAborted);

#if SQLSERVER
    private static partial Task<List<OrderDto>> ReadSqlServerAsync(HttpContext ctx, ODataQuery<OrderDto> q);
#else
    private static Task<List<OrderDto>> ReadSqlServerAsync(HttpContext ctx, ODataQuery<OrderDto> q) =>
        throw new InvalidOperationException("SQL Server is not in this build.");
#endif
}

[JsonSourceGenerationOptions(UseStringEnumConverter = true)]
[JsonSerializable(typeof(List<OrderDto>))]
internal sealed partial class RowsJson : JsonSerializerContext;
