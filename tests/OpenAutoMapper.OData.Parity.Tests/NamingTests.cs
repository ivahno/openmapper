using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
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
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.SqlServer;
using Xunit;

namespace OpenAutoMapper.OData.Parity.Tests;

/// <summary>Names a test vector of hard cases: acronyms, digits, underscores, non-ASCII capitals.</summary>
#pragma warning disable IDE1006 // The member names are the test cases, lower case and '_' prefixes among them.
[ODataEntity(Naming = ODataNamingPolicy.CamelCase)]
public sealed partial class NamingVector
{
    [Key]
    public int ID { get; init; }

    public string? HTTPStatus { get; init; }

    public string? IOStream { get; init; }

    public string? URLValue { get; init; }

    public string? XMLHttpRequest { get; init; }

    public string? A { get; init; }

    public string? aB { get; init; }

    public string? ABC { get; init; }

    public string? Name2 { get; init; }

    public string? SKU2Code { get; init; }

    public string? Value1A { get; init; }

    public string? A1B2 { get; init; }

    public string? ÉCOLE { get; init; }

    public string? Ünicode { get; init; }

    public string? _Under { get; init; }

    public string? IPv6Address { get; init; }

    public string? MyURL { get; init; }

    public string? CustomerName { get; init; }

    public string? already { get; init; }

    public string? IsHTTP { get; init; }

    public string? MyHTTPRequest { get; init; }

    public string? A_B { get; init; }

    public string? OrderID { get; init; }

    public string? B2BOrder { get; init; }

    public string? V2API { get; init; }
}
#pragma warning restore IDE1006

/// <summary>The rows of the parity table in lower camel case, as 1.3.1 had to write it: [JsonPropertyName] on every member.</summary>
[ODataEntity]
public sealed partial class CamelByHand
{
    [JsonPropertyName("id")] public int Id { get; init; }

    [JsonPropertyName("name")] public string Name { get; init; } = "";

    [JsonPropertyName("stamp")] public DateTime Stamp { get; init; }

    [JsonPropertyName("maybe")] public DateTime? Maybe { get; init; }

    [JsonPropertyName("created")] public DateTimeOffset Created { get; init; }

    [JsonPropertyName("day")] public DateOnly Day { get; init; }

    [JsonPropertyName("amount")] public decimal Amount { get; init; }

    [JsonPropertyName("qty")] public int? Qty { get; init; }
}

/// <summary>The same with the 1.3.2 attribute.</summary>
[ODataEntity(Naming = ODataNamingPolicy.CamelCase)]
public sealed partial class CamelRow
{
    public int Id { get; init; }

    public string Name { get; init; } = "";

    public DateTime Stamp { get; init; }

    public DateTime? Maybe { get; init; }

    public DateTimeOffset Created { get; init; }

    public DateOnly Day { get; init; }

    public decimal Amount { get; init; }

    public int? Qty { get; init; }
}

/// <summary>Microsoft.AspNetCore.OData with EnableLowerCamelCase() over the parity rows.</summary>
public sealed class CamelRowsController(IReadOnlyList<MsRow> rows) : ODataController
{
    [EnableQuery(MaxTop = 100, MaxNodeCount = 100)]
    public IQueryable<MsRow> Get() => rows.AsQueryable();
}

/// <summary>
/// Lower camel case naming (1.3.2 S1) against the two references the plan names: System.Text.Json's
/// JsonNamingPolicy.CamelCase and Microsoft.OData.ModelBuilder's LowerCamelCaser (EnableLowerCamelCase).
/// </summary>
[Collection(ParityGroup.Name)]
public sealed class NamingTests(ParityFixture db)
{
    [Fact]
    public void The_generator_names_the_test_vector_as_Microsoft_OData_ModelBuilder_does_and_System_Text_Json_but_six()
    {
        var lower = new LowerCamelCaser();
        var members = ODataEntityType.Of<NamingVector>().Members;
        members.Should().HaveCount(25);
        var jsonDiffers = new List<string>();
        foreach (var m in members)
        {
            m.Name.Should().Be(lower.ToLowerCamelCase(m.ClrName), "Microsoft.OData.ModelBuilder (EnableLowerCamelCase) names {0} so", m.ClrName);
            if (JsonNamingPolicy.CamelCase.ConvertName(m.ClrName) != m.Name)
            {
                jsonDiffers.Add(m.ClrName + " " + m.Name + "/" + JsonNamingPolicy.CamelCase.ConvertName(m.ClrName));
            }
        }

        // Where the references part: a name that starts with an upper-case letter, whose second character isn't upper case
        // and is followed by two upper-case ones, or by one that ends the name.
        jsonDiffers.Should().BeEquivalentTo(["MyURL myurl/myURL", "IsHTTP ishttp/isHTTP", "MyHTTPRequest myhttpRequest/myHTTPRequest", "A_B a_b/a_B", "B2BOrder b2bOrder/b2BOrder", "V2API v2api/v2API"]);
        foreach (var m in members)
        {
            var n = m.ClrName;
            var second = n.Length > 2 && char.IsUpper(n[0]) && !char.IsUpper(n[1]) && char.IsUpper(n[2]) && (n.Length == 3 || char.IsUpper(n[3]));
            (JsonNamingPolicy.CamelCase.ConvertName(m.ClrName) != m.Name).Should().Be(second, "the rule the docs give, for {0}", m.ClrName);
        }
        members.Select(m => m.Name).Should().Contain(["id", "httpStatus", "ioStream", "urlValue", "xmlHttpRequest", "skU2Code", "école", "_Under", "already", "orderID"]);
    }

    [Fact]
    public void The_attribute_gives_the_member_table_the_hand_written_names_gave()
    {
        var byHand = ODataEntityType.Of<CamelByHand>().Members;
        var byAttribute = ODataEntityType.Of<CamelRow>().Members;
        byAttribute.Select(m => (m.Index, m.Name, m.ClrName, m.Kind, m.Nullable, m.EdmType))
            .Should().Equal(byHand.Select(m => (m.Index, m.Name, m.ClrName, m.Kind, m.Nullable, m.EdmType)));
        byAttribute.Select(m => m.JsonName.ToString()).Should().Equal(byHand.Select(m => m.JsonName.ToString()));
    }

    [ParityFact]
    public async Task Camel_case_payloads_and_identifiers_match_Microsofts_EnableLowerCamelCase()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(db.Rows);
        var model = new ODataConventionModelBuilder();
        model.EntitySet<MsRow>("CamelRows");
        model.EnableLowerCamelCase();
        builder.Services.AddControllers().AddApplicationPart(typeof(CamelRowsController).Assembly)
            .AddOData(o => o.Select().Filter().OrderBy().Count().SetMaxTop(100).AddRouteComponents("odata", model.GetEdmModel()));
        builder.Services.AddScoped(_ => new SqlConnection(db.SqlServer));
        builder.Services.AddScoped(sp => new SqlServerSession(sp.GetRequiredService<SqlConnection>()));
        await using var app = builder.Build();
        app.MapControllers();
        app.MapODataService<SqlServerSession>("/ours").MapEntitySet("CamelRows", s => new SqlSource<CamelRow>(s, SqlServerDialect.Instance, ParityHosts.SqlServerRows, []));
        await app.StartAsync();
        using var client = app.GetTestClient();

        foreach (var query in new[]
        {
            "$select=id,stamp,maybe,created,day,amount,qty,name&$orderby=id",
            "$filter=stamp ge 2026-12-11T00:00:00Z and contains(name,'o')&$orderby=maybe desc,id&$select=id,name",
            "$filter=qty gt 3&$count=true&$top=2&$orderby=amount desc&$select=id,amount",
        })
        {
            using var ms = JsonDocument.Parse(await client.GetStringAsync(new Uri("/odata/CamelRows?" + query.Replace(" ", "%20", StringComparison.Ordinal), UriKind.Relative)));
            using var ours = JsonDocument.Parse(await client.GetStringAsync(new Uri("/ours/CamelRows?" + query.Replace(" ", "%20", StringComparison.Ordinal), UriKind.Relative)));
            var expected = ms.RootElement.GetProperty("value").EnumerateArray().ToArray();
            var actual = ours.RootElement.GetProperty("value").EnumerateArray().ToArray();
            actual.Select(r => r.GetProperty("id").GetInt32()).Should().Equal(expected.Select(r => r.GetProperty("id").GetInt32()), query);
            for (var i = 0; i < actual.Length; i++)
            {
                actual[i].EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)
                    .Should().Equal(expected[i].EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal), query);
            }

            if (ms.RootElement.TryGetProperty("@odata.count", out var count))
            {
                ours.RootElement.GetProperty("@odata.count").GetInt64().Should().Be(count.GetInt64());
            }
        }

        using var bad = await client.GetAsync(new Uri("/ours/CamelRows?$filter=Stamp%20ge%202026-12-11T00:00:00Z", UriKind.Relative));
        bad.StatusCode.Should().Be(HttpStatusCode.OK, "a case-insensitive match is accepted when it is unambiguous (ADR 0004 D9)");
        await app.StopAsync();
    }
}
