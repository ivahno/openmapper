using System.Security.Claims;
using System.Text.Json.Serialization;
using OpenAutoMapper.OData;
using OpenAutoMapper.Sql;

namespace OpenAutoMapper.Samples.OData.Endpoints;

// What a developer writes to use OData without its envelope: parse the query, compose it around the base query and
// materialize view models with ToListAsync (members outside $select keep their defaults), then serialize them as the
// application likes (here source-generated System.Text.Json). MapGetWithODataErrors answers a bad query, a data error
// or a timeout with an OData error, as the OData endpoints do.
public static class Rows
{
    public static void MapRows<TSession>(this IEndpointRouteBuilder app, Func<TSession, ClaimsPrincipal, SqlSource<OrderDto>> orders)
        where TSession : notnull =>
        app.MapGetWithODataErrors("/rows/Orders", async ctx =>
        {
            var query = ODataQuery.Parse<OrderDto>(ctx.Request.QueryString.Value);
            var rows = await query.ApplyTo(orders(ctx.RequestServices.GetRequiredService<TSession>(), ctx.User)).ToListAsync(ctx.RequestAborted);
            await ctx.Response.WriteAsJsonAsync(rows, RowsJson.Default.ListOrderDto, cancellationToken: ctx.RequestAborted);
        });
}

[JsonSourceGenerationOptions(UseStringEnumConverter = true)]
[JsonSerializable(typeof(List<OrderDto>))]
internal sealed partial class RowsJson : JsonSerializerContext;
