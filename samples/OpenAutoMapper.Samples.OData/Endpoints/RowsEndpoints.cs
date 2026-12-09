using System.Text.Json;
using System.Text.Json.Serialization;
using OpenAutoMapper.OData;
using OpenAutoMapper.Samples.OData.Data;
using OpenAutoMapper.Sql.Postgres;

namespace OpenAutoMapper.Samples.OData.Endpoints;

// What a developer writes to use OData without its envelope (PLAN-odata.md §4 "without HTTP"): parse the query, compose
// it around the base query and materialize view models with ToListAsync (members outside $select keep their defaults),
// then serialize them as the application likes (here source-generated System.Text.Json).
//
// Outside MapODataService the endpoint is the developer's to protect and to answer: Program.cs requires the same
// authorization policy as the OData service, and errors become JSON here. ToListAsync already turns what the client
// can cause into an ODataException: a bad query (400), a data error such as a division by zero (400), a timeout (503).
public static partial class RowsEndpoints
{
    private static readonly Action<ILogger, Exception?> _logFailure =
        LoggerMessage.Define(LogLevel.Error, new EventId(1, "RowsFailure"), "GET /rows/Orders failed.");

    private static readonly Action<ILogger, int, string, string, Exception?> _logUnserved =
        LoggerMessage.Define<int, string, string>(LogLevel.Warning, new EventId(2, "RowsUnserved"), "GET /rows/Orders answered {Status} {Code}: {Detail}");

    public static IEndpointConventionBuilder MapRows(this IEndpointRouteBuilder app, string provider) =>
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
                if (e.Status >= 500)
                {
                    _logUnserved(Logger(ctx), e.Status, e.Code, (e.InnerException?.Message ?? e.Message).ReplaceLineEndings(" "), null);
                }

                await WriteErrorAsync(ctx, e.Status, e.Code, e.Message);
            }
            catch (Exception) when (ctx.RequestAborted.IsCancellationRequested)
            {
                // The client went away.
            }
            catch (Exception e) when (!ctx.Response.HasStarted)
            {
                // The server's failure (the database is down, a bug): logged, and a JSON error rather than a bare 500.
                _logFailure(Logger(ctx), e);
                await WriteErrorAsync(ctx, StatusCodes.Status500InternalServerError, "ServerError", "The request failed on the server.");
            }
        }));

    private static ILogger Logger(HttpContext ctx) =>
        ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(RowsEndpoints).FullName!);

    private static async Task WriteErrorAsync(HttpContext ctx, int status, string code, string message)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        await using var w = new Utf8JsonWriter(ctx.Response.Body);
        w.WriteStartObject();
        w.WriteStartObject("error");
        w.WriteString("code", code);
        w.WriteString("message", message);
        w.WriteEndObject();
        w.WriteEndObject();
    }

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
