using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData;
using Microsoft.AspNetCore.OData.Query;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.OData.ModelBuilder;
using Npgsql;
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.Postgres;
using OpenAutoMapper.Sql.SqlServer;

namespace OpenAutoMapper.OData.Parity.Tests;

/// <summary>Microsoft.AspNetCore.OData over the in-memory rows, with <c>ODataOptions.TimeZone</c> = the zone.</summary>
public sealed class RowsController(IReadOnlyList<MsRow> rows) : ODataController
{
    [EnableQuery(MaxTop = 100, MaxNodeCount = 100)]
    public IQueryable<MsRow> Get() => rows.AsQueryable();
}

/// <summary>The two stacks, each on TestServer: Microsoft's (one app per zone) and OpenAutoMapper's (one service per provider and zone).</summary>
internal static class ParityHosts
{
    public static async Task<WebApplication> MicrosoftAsync(IReadOnlyList<MsRow> rows, TimeZoneInfo zone)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(rows);
        var model = new ODataConventionModelBuilder();
        model.EntitySet<MsRow>("Rows");
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(RowsController).Assembly)
            .AddOData(o =>
            {
                o.Select().Filter().OrderBy().Count().SetMaxTop(100).AddRouteComponents("odata", model.GetEdmModel());
                o.TimeZone = zone;
            });
        var app = builder.Build();
        app.MapControllers();
        await app.StartAsync().ConfigureAwait(false);
        return app;
    }

    /// <summary>
    /// <c>/ours/{provider}/{zone index}/Rows</c>: MapODataService over SQL Server (<c>ms</c>) and PostgreSQL (<c>pg</c>)
    /// with <see cref="ODataServiceOptions.DateTimeZone"/> = each zone.
    /// </summary>
    public static async Task<WebApplication> OursAsync(ParityFixture db, IReadOnlyList<TimeZoneInfo> zones)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddScoped(_ => new SqlConnection(db.SqlServer));
        builder.Services.AddScoped(sp => new SqlServerSession(sp.GetRequiredService<SqlConnection>()));
        builder.Services.AddScoped(_ => new NpgsqlConnection(db.Postgres));
        builder.Services.AddScoped(sp => new PostgresSession(sp.GetRequiredService<NpgsqlConnection>()));
        var app = builder.Build();
        for (var i = 0; i < zones.Count; i++)
        {
            var options = new ODataServiceOptions { DateTimeZone = zones[i] };
            app.MapODataService<SqlServerSession>("/ours/ms/" + i, options).MapEntitySet("Rows", s => new SqlSource<ParityRow>(s, SqlServerDialect.Instance, SqlServerRows, []));
            app.MapODataService<PostgresSession>("/ours/pg/" + i, options).MapEntitySet("Rows", s => new SqlSource<ParityRow>(s, PostgresDialect.Instance, PostgresRows, []));
        }

        await app.StartAsync().ConfigureAwait(false);
        return app;
    }

    internal static SqlSourceDescription SqlServerRows { get; } = new(
        "Parity.Rows",
        new SqlTemplate(["SELECT r.id, r.name, r.stamp, r.maybe, r.created, r.day, r.amount, r.qty FROM dbo.parity_rows r"], []),
        [
            new("Id", "id", "int", false),
            new("Name", "name", "nvarchar(50)", false),
            new("Stamp", "stamp", "datetime2(7)", false),
            new("Maybe", "maybe", "datetime2(7)", true),
            new("Created", "created", "datetimeoffset(7)", false),
            new("Day", "day", "date", false),
            new("Amount", "amount", "decimal(12,2)", false),
            new("Qty", "qty", "int", true),
        ]);

    internal static SqlSourceDescription PostgresRows { get; } = new(
        "Parity.Rows",
        new SqlTemplate(["SELECT r.id, r.name, r.stamp, r.maybe, r.created, r.day, r.amount, r.qty FROM parity_rows r"], []),
        [
            new("Id", "id", "integer", false),
            new("Name", "name", "character varying(50)", false),
            new("Stamp", "stamp", "timestamp without time zone", false),
            new("Maybe", "maybe", "timestamp without time zone", true),
            new("Created", "created", "timestamp with time zone", false),
            new("Day", "day", "date", false),
            new("Amount", "amount", "numeric(12,2)", false),
            new("Qty", "qty", "integer", true),
        ]);
}
