using System.Data.Common;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenAutoMapper.OData.Composition;
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.Postgres;
using Xunit;

namespace OpenAutoMapper.OData.Tests;

/// <summary>
/// K3 L2: an entity type is its view model's CLR type (its one static member table), not its OData name. Two nested
/// view models Admin.Item and Pub.Item in one namespace both have the OData name Test.Item; sets were matched by name, so
/// the startup check passed, $metadata showed one type's properties and $expand read the other set's base query. The
/// generator reports two such types in one project (OMODATA010); the service refuses them across projects.
/// </summary>
public sealed class IdentityTests
{
    [Fact]
    public async Task Two_view_models_with_one_OData_name_are_refused_when_mapped()
    {
        await using var app = NewApp();
        var odata = app.MapODataService<FakeSession>("/odata").MapEntitySet("AdminItems", (s, _) => Source<AdminItem>(s));

        Assert.Throws<InvalidOperationException>(() => odata.MapEntitySet("PubItems", (s, _) => Source<PubItem>(s))).Message.Should().Be(
            "Entity sets 'AdminItems' and 'PubItems' of the OData service at '/odata' map two view models with the same OData name, Test.Item. "
            + "Rename one, or move it to another namespace (OMODATA010 reports this within one project).");
    }

    [Fact]
    public async Task A_navigation_reads_the_set_of_its_own_target_type_not_one_of_the_same_name()
    {
        // Holder.Item leads to Pub.Item; only Admin.Item (the same OData name) is mapped.
        var logs = new List<(LogLevel Level, string Message, Exception? Exception)>();
        await using var app = NewApp(logs);
        app.MapODataService<FakeSession>("/odata")
            .MapEntitySet("Holders", (s, _) => Source<Holder>(s))
            .MapEntitySet("AdminItems", (s, _) => Source<AdminItem>(s));

        try
        {
            await app.StartAsync();
            logs.Should().ContainSingle(l => l.Level == LogLevel.Critical).Which.Exception!.InnerException!.Message.Should().Be(
                "Navigation 'Holder.Item' leads to Test.Item. No entity set of the OData service at '/odata' maps Item; map one, or mark the navigation [ODataIgnore].");
        }
        finally
        {
            Environment.ExitCode = 0;   // the failed start set it (process-wide)
        }
    }

    [Fact]
    public void Navigation_sources_are_keyed_by_type_instance()
    {
        var resolved = new List<ODataEntityType>();
        var sources = new NavigationSources(t =>
        {
            resolved.Add(t);
            return NavigationSource.Of(Source<PubItem>(new FakeSession()));
        }, ODataEntityType.Of<AdminItem>(), NavigationSource.Of(Source<AdminItem>(new FakeSession())));

        // The root's type is Admin.Item; the navigation leads to Pub.Item, of the same name: it is resolved, not the root's.
        sources.For(Holder.EntityType.Navigations[0]);
        resolved.Should().ContainSingle().Which.Should().BeSameAs(ODataEntityType.Of<PubItem>());
    }

    private static SqlSource<T> Source<T>(ISqlSession session) =>
        new(session, PostgresDialect.Instance, new SqlSourceDescription("Test.Data." + typeof(T).Name, new SqlTemplate(["SELECT x.id FROM x"], []),
            [new SqlSourceColumn("Id", "id", "integer", false), new SqlSourceColumn("ItemId", "item_id", "integer", false)]), []);

    private static WebApplication NewApp(List<(LogLevel Level, string Message, Exception? Exception)>? logs = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new ListLogger(logs ?? []));
        builder.Services.AddScoped<FakeSession>();
        return builder.Build();
    }

    // Hand-written as the generator writes them (one cached member table per type): the generator itself refuses two
    // types with one OData name in a project (OMODATA010), which is the case under test.
    public sealed class AdminItem : IODataEntity<AdminItem>
    {
        public static ODataEntityType EntityType { get; } = new("Test", "Item", [new ODataMember(0, "Id", "Id", ValueKind.Int32, false)], [0], []);

        public static void WriteSelected(Utf8JsonWriter writer, DbDataReader reader, ReadOnlySpan<int> ordinals)
        {
        }
    }

    public sealed class PubItem : IODataEntity<PubItem>
    {
        public static ODataEntityType EntityType { get; } = new("Test", "Item", [new ODataMember(0, "Id", "Id", ValueKind.Int32, false)], [0], []);

        public static void WriteSelected(Utf8JsonWriter writer, DbDataReader reader, ReadOnlySpan<int> ordinals)
        {
        }
    }

    public sealed class Holder : IODataEntity<Holder>
    {
        public static ODataEntityType EntityType { get; } = new("Test", "Holder",
            [new ODataMember(0, "Id", "Id", ValueKind.Int32, false), new ODataMember(1, "ItemId", "ItemId", ValueKind.Int32, false)], [0],
            [new ODataNavigation("Item", false, "ItemId", static () => ODataEntityType.Of<PubItem>())]);

        public static void WriteSelected(Utf8JsonWriter writer, DbDataReader reader, ReadOnlySpan<int> ordinals)
        {
        }
    }
}
