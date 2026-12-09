#!/usr/bin/env bash
#
# Packaged-consumer smoke test.
#
# Installs the real NuGet packages into throwaway consumer projects and asserts that the generators are actually
# DELIVERED and RUN the way `dotnet add package` delivers them, and that the `oam` tool installs and works on a
# consumer. The in-repo test projects reference the generators as projects, so they cannot catch packaging bugs
# (1.0.0 shipped without its generator; the DI factory was never registered).
#
# Usage:
#   eng/package-smoke-test.sh                build the solution, pack it (a unique prerelease version), consume it
#   eng/package-smoke-test.sh --feed <dir>   consume packages packed earlier: CI's release dry run, or in release.yml
#                                            the very packages it is about to push
# Environment:
#   SMOKE_SQL=1                 start a SQL Server container (docker) and run the database checks
#   SMOKE_OLDEST_SDK=<version>  also build and run the consumers with exactly that SDK (the oldest supported)
#   SMOKE_TOO_OLD_SDK=<version> also check that an SDK too old to load the generators stops the build (OM0001)
#   SMOKE_FRAMEWORKS            the SQL consumer's target frameworks (default: net8.0;net10.0;net11.0)
#
# Requires: dotnet SDK on PATH, network access to nuget.org; docker and openssl for SMOKE_SQL. Runs under bash 3.2
# (macOS) and Git Bash (Windows).

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONFIG="${CONFIGURATION:-Release}"
FRAMEWORKS="${SMOKE_FRAMEWORKS:-net8.0;net10.0;net11.0}"
OLDEST_FRAMEWORKS="net8.0;net10.0"
SQL_IMAGE="${SMOKE_SQL_IMAGE:-mcr.microsoft.com/mssql/server:2022-CU27-ubuntu-22.04}"
GIVEN_FEED=""
while [ $# -gt 0 ]; do
  case "$1" in
    --feed) GIVEN_FEED="${2:?--feed needs a folder}"; shift 2 ;;
    *) echo "usage: eng/package-smoke-test.sh [--feed <dir>]"; exit 2 ;;
  esac
done

# The physical path: on macOS mktemp answers /var/folders/..., a symlink to /private/var, and NuGet's restore then
# drops a ProjectReference it resolves to the other spelling (the library-to-app check below would pass vacuously).
WORK="$(cd "$(mktemp -d)" && pwd -P)"
SQL_CONTAINER=""
cleanup() {
  if [ -n "$SQL_CONTAINER" ]; then docker rm -f "$SQL_CONTAINER" >/dev/null 2>&1 || true; fi
  rm -rf "$WORK"
}
trap cleanup EXIT

fail() { echo "FAIL: $1"; if [ -n "${2:-}" ] && [ -f "$2" ]; then cat "$2"; fi; exit 1; }
# A path written into a file must be a Windows path under Git Bash (arguments are converted, file contents aren't).
native() { if command -v cygpath >/dev/null 2>&1; then cygpath -m "$1"; else printf '%s' "$1"; fi; }
frameworks() { printf '%s' "$1" | tr ';' ' '; }

# ---------------------------------------------------------------------------------------------------------------
# The packages: packed here, or copied from --feed (only the .nupkg files: a release folder also holds symbols and
# the SBOM).
FEED="$WORK/feed"
mkdir -p "$FEED"
if [ -z "$GIVEN_FEED" ]; then
  BASE="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$REPO_ROOT/Directory.Build.props" | head -1)"
  # A version no cache has seen: 1.0.2 itself is on nuget.org and in ~/.nuget/packages.
  PACK_VERSION="$BASE-smoke.$(date +%s)"
  echo "==> Building the solution as $PACK_VERSION and packing it"
  dotnet build "$REPO_ROOT/OpenAutoMapper.slnx" -c "$CONFIG" -p:Version="$PACK_VERSION" >"$WORK/build.log" 2>&1 \
    || fail "solution build failed" "$WORK/build.log"
  CONFIGURATION="$CONFIG" PACK_VERSION="$PACK_VERSION" "$REPO_ROOT/eng/pack-and-verify.sh" "$WORK/packed" || fail "pack-and-verify failed"
  cp "$WORK/packed"/*.nupkg "$FEED/"
else
  cp "$GIVEN_FEED"/*.nupkg "$FEED/" || fail "no packages in $GIVEN_FEED"
fi

PKG_VERSION="$(ls "$FEED"/OpenAutoMapper.[0-9]*.nupkg 2>/dev/null | head -1 | sed -E 's/.*OpenAutoMapper\.([0-9][^/]*)\.nupkg/\1/')"
[ -n "$PKG_VERSION" ] || fail "the OpenAutoMapper package is not in $FEED"
echo "==> Consuming version $PKG_VERSION on $(uname -s), SDK $(dotnet --version)"

# Restores see only these packages: a cache of their own, and OpenAutoMapper* from the local feed only, so a
# published package of the same version can't stand in for the one under test.
export NUGET_PACKAGES="$(native "$WORK/nuget-packages")"
cat > "$WORK/nuget.config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$(native "$FEED")" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local">
      <package pattern="OpenAutoMapper" />
      <package pattern="OpenAutoMapper.*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
EOF

# ---------------------------------------------------------------------------------------------------------------
# Consumer 1: the mapper, direct and through DI (the 1.0.0 packaging and DI bugs).
write_mapper_consumer() {
  local dir="$1" tfm="${2:-net10.0}"
  mkdir -p "$dir"
  cat > "$dir/mapper-consumer.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>$tfm</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <!-- Single install must deliver the generator (1.0.0 packaging bug). -->
    <PackageReference Include="OpenAutoMapper" Version="$PKG_VERSION" />
    <!-- DI-only install must also deliver the generator transitively. -->
    <PackageReference Include="OpenAutoMapper.DependencyInjection" Version="$PKG_VERSION" />
    <PackageReference Include="Microsoft.Extensions.DependencyInjection" Version="10.0.0" />
    <!-- Resolves to 8.0.2 with warning NU1603, so every restore prints a warning before the JSON oam doctor reads
         (real projects do: NuGet audit warnings; OM8). -->
    <PackageReference Include="Microsoft.Extensions.Logging.Abstractions" Version="8.0.2-oam-smoke" />
  </ItemGroup>
</Project>
EOF
  cat > "$dir/Program.cs" <<'EOF'
using OpenAutoMapper;
using Microsoft.Extensions.DependencyInjection;

public class Order { public int Id { get; set; } public string CustomerName { get; set; } = ""; public decimal Total { get; set; } }
public class OrderDto { public int Id { get; set; } public string CustomerName { get; set; } = ""; public decimal Total { get; set; } }
public class OrderProfile : Profile { public OrderProfile() => CreateMap<Order, OrderDto>(); }

public static class Program
{
    public static int Main()
    {
        // 1) Direct MapperConfiguration flow (README quick start).
        var config = new MapperConfiguration(cfg => cfg.AddProfile<OrderProfile>());
        var mapper = config.CreateMapper();
        var dto = mapper.Map<OrderDto>(new Order { Id = 1, CustomerName = "Jane Doe", Total = 49.99m });
        if (dto.Id != 1 || dto.CustomerName != "Jane Doe" || dto.Total != 49.99m)
        {
            System.Console.Error.WriteLine("FAIL: direct mapping produced wrong result");
            return 1;
        }

        // 2) DI flow: resolving IMapper exercises CreateMapper(serviceCtor).
        var sp = new ServiceCollection()
            .AddAutoMapper(cfg => cfg.CreateMap<Order, OrderDto>(), typeof(Program).Assembly)
            .BuildServiceProvider();
        var diMapper = sp.GetRequiredService<IMapper>();
        var diDto = diMapper.Map<OrderDto>(new Order { Id = 2, CustomerName = "DI", Total = 10m });
        if (diDto.Id != 2 || diDto.CustomerName != "DI")
        {
            System.Console.Error.WriteLine("FAIL: DI mapping produced wrong result");
            return 1;
        }

        System.Console.WriteLine("SMOKE OK: direct + DI mapping work from packaged generator");
        return 0;
    }
}
EOF
}

# Consumer 2: SQL. Both generators in one compilation, every target framework at its default C# version (12 on
# net8.0) and with warnings as errors, so generated code that needs a newer compiler or warns fails here.
write_sql_consumer() {
  local dir="$1" tfms="$2"
  mkdir -p "$dir/Data"
  cat > "$dir/sql-consumer.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFrameworks>$tfms</TargetFrameworks>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <!-- Vulnerability advisories published later for a dependency must not fail an old commit's smoke. -->
    <WarningsNotAsErrors>NU1901;NU1902;NU1903;NU1904</WarningsNotAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="OpenAutoMapper" Version="$PKG_VERSION" />
    <PackageReference Include="OpenAutoMapper.Sql.SqlServer" Version="$PKG_VERSION" />
    <PackageReference Include="OpenAutoMapper.Sql.Testing" Version="$PKG_VERSION" />
  </ItemGroup>
  <!-- A net8.0 app that pins Microsoft.Extensions 8.x (as many do) must restore without NU1605. -->
  <ItemGroup Condition="'\$(TargetFramework)' == 'net8.0'">
    <PackageReference Include="Microsoft.Extensions.DependencyInjection.Abstractions" Version="8.0.2" />
    <PackageReference Include="Microsoft.Extensions.Logging.Abstractions" Version="8.0.2" />
  </ItemGroup>
</Project>
EOF
  # Hand-written as `oam sql scaffold` would write it; `oam sql scaffold --verify-types` checks it below.
  cat > "$dir/Data/SqlMetadata.cs" <<'EOF'
using OpenAutoMapper.Sql;

[assembly: SqlMetadata]
[assembly: SqlDefaultSchema("dbo")]

[assembly: SqlTable("dbo", "SmokeItem")]
[assembly: SqlColumn("dbo", "SmokeItem", "SmokeItemId", "int", IsKey = true, IsIdentity = true)]
[assembly: SqlColumn("dbo", "SmokeItem", "Sku", "varchar(20)")]
[assembly: SqlColumn("dbo", "SmokeItem", "Name", "nvarchar(100)", IsNullable = true)]
[assembly: SqlColumn("dbo", "SmokeItem", "Price", "decimal(10,2)")]
[assembly: SqlColumn("dbo", "SmokeItem", "RV", "rowversion", IsRowVersion = true)]
EOF
  cat > "$dir/Queries.cs" <<'EOF'
using OpenAutoMapper;
using OpenAutoMapper.Sql;

namespace Smoke;

public sealed record SmokeItem(int SmokeItemId, string Sku, string? Name, decimal Price, byte[] RV);

public sealed class SmokeItemDto
{
    public int SmokeItemId { get; set; }

    public string Sku { get; set; } = "";

    public decimal Price { get; set; }
}

public sealed class SmokeProfile : Profile
{
    public SmokeProfile() => CreateMap<SmokeItem, SmokeItemDto>();
}

public static partial class SmokeQueries
{
    [Sql("INSERT INTO dbo.SmokeItem (Sku, Name, Price) OUTPUT INSERTED.SmokeItemId VALUES (@sku, @name, @price);")]
    public static partial Task<int> AddAsync(this ISqlSession session, string sku, string? name, decimal price, CancellationToken cancellationToken);

    [Sql("SELECT SmokeItemId, Sku, Name, Price, RV FROM dbo.SmokeItem WHERE Sku = @sku;")]
    public static partial Task<SmokeItem?> FindAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);

    [Sql("SELECT SmokeItemId, Sku, Name, Price, RV FROM dbo.SmokeItem ORDER BY SmokeItemId;")]
    public static partial Task<IReadOnlyList<SmokeItem>> AllAsync(this ISqlSession session, CancellationToken cancellationToken);

    [Sql("UPDATE dbo.SmokeItem SET Price = @price OUTPUT INSERTED.RV WHERE SmokeItemId = @id AND RV = @rv;")]
    public static partial Task<byte[]?> SetPriceAsync(this ISqlSession session, decimal price, int id, byte[] rv, CancellationToken cancellationToken);

    [Sql("DELETE FROM dbo.SmokeItem WHERE Sku = @sku;")]
    public static partial Task<int> DeleteAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);
}
EOF
  cat > "$dir/Program.cs" <<'EOF'
using Microsoft.Data.SqlClient;
using OpenAutoMapper;
using OpenAutoMapper.Sql.Schema;
using OpenAutoMapper.Sql.SqlServer;
using OpenAutoMapper.Sql.Testing;
using Smoke;

var framework = AppContext.TargetFrameworkName;
var assembly = typeof(SmokeQueries).Assembly;
var queries = QueryRegistry.Names(assembly).Count;
var tables = MetadataRegistry.Names(assembly).Count;
var mapper = new MapperConfiguration(cfg => cfg.AddProfile<SmokeProfile>()).CreateMapper();
var dto = mapper.Map<SmokeItemDto>(new SmokeItem(7, "SKU-7", null, 1.50m, new byte[8]));
if (queries != 5 || tables != 1 || dto.SmokeItemId != 7 || dto.Sku != "SKU-7" || dto.Price != 1.50m)
{
    Console.Error.WriteLine($"FAIL: {queries} queries and {tables} tables registered, mapped {dto.SmokeItemId} {dto.Sku} {dto.Price}");
    return 1;
}

Console.WriteLine($"SQL SMOKE OK (built, {framework}): {queries} queries and {tables} table registered, mapper and SQL generators ran");
if (args is not ["database"])
{
    return 0;
}

var ct = CancellationToken.None;
await using var connection = new SqlConnection(Environment.GetEnvironmentVariable("OAM_SMOKE_CONNECTION") ?? throw new InvalidOperationException("Set OAM_SMOKE_CONNECTION."));
await connection.OpenAsync(ct);
var session = new SqlServerSession(connection);

// One row per framework, so the runs don't collide; removed first in case an earlier run stopped half-way.
var sku = $"SMOKE-NET{Environment.Version.Major}";
await session.DeleteAsync(sku, ct);
var id = await session.AddAsync(sku, "Smoke ✓", 9.99m, ct);
var found = await session.FindAsync(sku, ct);
var fresh = found is null ? null : await session.SetPriceAsync(10.50m, id, found.RV, ct);
var stale = found is null ? null : await session.SetPriceAsync(11.00m, id, found.RV, ct);
var listed = (await session.AllAsync(ct)).Any(i => i.SmokeItemId == id && i.Price == 10.50m);
var deleted = await session.DeleteAsync(sku, ct);
if (found is not { Name: "Smoke ✓", Price: 9.99m } || fresh is not { Length: 8 } || stale is not null || !listed || deleted != 1)
{
    Console.Error.WriteLine($"FAIL: found {found?.Name} {found?.Price}, fresh {fresh?.Length}, stale {stale?.Length}, listed {listed}, deleted {deleted}");
    return 1;
}

// The schema checks of the packaged OpenAutoMapper.Sql.Testing, against the same database.
var reports = await new SchemaVerifier(new SqlServerSchemaDescriber(session)).VerifyAsync(assembly, ct);
foreach (var report in reports)
{
    report.ThrowIfFailed();
}

Console.WriteLine($"SQL SMOKE OK (database, {framework}): insert, read, compare-and-set, delete; {reports.Count} schema checks passed");
return 0;
EOF
}

# Consumer 3: PostgreSQL. Its generator from the package, on every target framework with warnings as errors (only
# OMSQL021, "not described", stays a warning: there is no database here to describe against), and a net8.0 app that
# pins Microsoft.Extensions 8.x restores with the Npgsql floor of ADR 0003 D6.
write_pg_consumer() {
  local dir="$1" tfms="$2"
  mkdir -p "$dir"
  cat > "$dir/pg-consumer.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFrameworks>$tfms</TargetFrameworks>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <WarningsNotAsErrors>NU1901;NU1902;NU1903;NU1904;OMSQL021</WarningsNotAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="OpenAutoMapper.Sql.Postgres" Version="$PKG_VERSION" />
  </ItemGroup>
  <ItemGroup Condition="'\$(TargetFramework)' == 'net8.0'">
    <PackageReference Include="Microsoft.Extensions.Logging.Abstractions" Version="8.0.2" />
  </ItemGroup>
</Project>
EOF
  cat > "$dir/Program.cs" <<'EOF'
using OpenAutoMapper.Sql;

namespace PgSmoke;

public sealed record Item(long ItemId, string Sku, string? Name, decimal Price, string[] Tags);

public static partial class Queries
{
    [Sql("select item_id, sku, name, price, tags from shop.item where item_id = any(@ids) and sku <> @sku")]
    public static partial Task<IReadOnlyList<Item>> ItemsAsync(this ISqlSession session, long[] ids, string sku, CancellationToken cancellationToken);

    [Sql("update shop.item set price = @price where item_id = @id and xmin = @version returning xmin")]
    public static partial Task<uint?> SetPriceAsync(this ISqlSession session, decimal price, long id, uint version, CancellationToken cancellationToken);
}

public static class Program
{
    public static int Main()
    {
        // The generated bodies exist (a missing one is CS8795 at build time); nothing here needs a database.
        Func<ISqlSession, long[], string, CancellationToken, Task<IReadOnlyList<Item>>> items = Queries.ItemsAsync;
        Console.WriteLine(items.Method.Name == "ItemsAsync" ? "PG SMOKE OK (built)" : "?");
        return 0;
    }
}
EOF
}

# A library on one provider referenced by an app on the other (ADR 0003 D5): through a project reference the library's
# generator reaches the app too, so the app's ISqlSession method is ambiguous (OMSQL022); with the library's reference
# PrivateAssets="all" only the app's own generator runs and the method is SQL Server's.
write_routing_consumers() {
  local dir="$1" private="$2"
  mkdir -p "$dir/PgLib" "$dir/App"
  cat > "$dir/PgLib/PgLib.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
  <ItemGroup><PackageReference Include="OpenAutoMapper.Sql.Postgres" Version="$PKG_VERSION" $private /></ItemGroup>
</Project>
EOF
  printf '%s\n' 'using OpenAutoMapper.Sql; namespace Lib; public static partial class P { [Sql("select 1::int")] public static partial Task<int> OneAsync(this ISqlSession s, CancellationToken ct); }' > "$dir/PgLib/P.cs"
  cat > "$dir/App/App.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
  <ItemGroup>
    <PackageReference Include="OpenAutoMapper.Sql.SqlServer" Version="$PKG_VERSION" />
    <ProjectReference Include="../PgLib/PgLib.csproj" />
  </ItemGroup>
</Project>
EOF
  printf '%s\n' 'using OpenAutoMapper.Sql; namespace App; public static partial class Q { [Sql("SELECT 1 AS One;")] public static partial Task<int> OneAsync(this ISqlSession s, CancellationToken ct); }' > "$dir/App/Q.cs"
}

# Consumer 4: OData. Installs only OpenAutoMapper.OData.AspNetCore (it must bring the OData generator through its
# dependency on OpenAutoMapper.OData), with the mapper and the SQL Server provider in the same compilation: each of the
# three generators an analyzer exactly once, generated code warning-free at each framework's default C# version. It runs
# the generated code without a database: the SqlSource<T> the SQL Server generator writes for a base query, and a service
# (MapODataService, MapEntitySet) without a server: it builds the endpoints, which checks that every navigation leads to a
# mapped entity set, serves $metadata, and answers requests the [ODataEntity] member table refuses with 400s.
# With "odata-only", the consumer references the hosting package alone (the too-old SDK check below).
write_odata_consumer() {
  local dir="$1" tfms="$2" mode="${3:-full}"
  mkdir -p "$dir"
  local refs='    <PackageReference Include="OpenAutoMapper.OData.AspNetCore" Version="'"$PKG_VERSION"'" />'
  if [ "$mode" = full ]; then
    refs="$refs
    <PackageReference Include=\"OpenAutoMapper\" Version=\"$PKG_VERSION\" />
    <PackageReference Include=\"OpenAutoMapper.Sql.SqlServer\" Version=\"$PKG_VERSION\" />"
  fi
  cat > "$dir/odata-consumer.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFrameworks>$tfms</TargetFrameworks>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <WarningsNotAsErrors>NU1901;NU1902;NU1903;NU1904</WarningsNotAsErrors>
  </PropertyGroup>
  <ItemGroup>
$refs
  </ItemGroup>
</Project>
EOF
  if [ "$mode" != full ]; then
    cat > "$dir/Program.cs" <<'EOF'
using System.ComponentModel.DataAnnotations;
using OpenAutoMapper.OData;

[ODataEntity]
public sealed partial record ItemDto
{
    [Key] public int Id { get; init; }
}

public static class Program
{
    public static int Main() => 0;
}
EOF
    return
  fi
  cat > "$dir/SqlMetadata.cs" <<'EOF'
using OpenAutoMapper.Sql;

[assembly: SqlMetadata]
[assembly: SqlDefaultSchema("dbo")]

[assembly: SqlTable("dbo", "odata_item")]
[assembly: SqlColumn("dbo", "odata_item", "id", "int", IsKey = true)]
[assembly: SqlColumn("dbo", "odata_item", "sku", "varchar(20)")]
[assembly: SqlColumn("dbo", "odata_item", "price", "decimal(10,2)")]
[assembly: SqlColumn("dbo", "odata_item", "kind", "int")]
[assembly: SqlColumn("dbo", "odata_item", "added_at", "datetimeoffset(7)", IsNullable = true)]
[assembly: SqlColumn("dbo", "odata_item", "category_id", "int")]

[assembly: SqlTable("dbo", "odata_category")]
[assembly: SqlColumn("dbo", "odata_category", "id", "int", IsKey = true)]
[assembly: SqlColumn("dbo", "odata_category", "name", "nvarchar(50)")]
EOF
  cat > "$dir/Program.cs" <<'EOF'
using System.ComponentModel.DataAnnotations;
using System.Text;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.SqlClient;
using OpenAutoMapper;
using OpenAutoMapper.OData;
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.SqlServer;

namespace ODataSmoke;

public enum ItemKind
{
    Part,
    Tool,
}

[ODataEntity]
public sealed partial record ItemDto
{
    [Key] public int Id { get; init; }
    public string Sku { get; init; } = "";
    public decimal Price { get; init; }
    public ItemKind Kind { get; init; }
    public DateTimeOffset? AddedAt { get; init; }
    public int CategoryId { get; init; }
    public CategoryDto? Category { get; init; }   // a navigation: joins on CategoryId, by convention
}

[ODataEntity]
public sealed partial record CategoryDto
{
    public int Id { get; init; }
    public string Name { get; init; } = "";
}

public sealed class ItemSummary
{
    public string Sku { get; set; } = "";

    public decimal Price { get; set; }
}

public sealed class SmokeProfile : Profile
{
    public SmokeProfile() => CreateMap<ItemDto, ItemSummary>();
}

public static partial class ItemData
{
    [Sql("SELECT i.id, i.sku, i.price, i.kind, i.added_at, i.category_id FROM dbo.odata_item i WHERE i.price >= @minPrice")]
    public static partial SqlSource<ItemDto> Items(SqlServerSession session, decimal minPrice);

    [Sql("SELECT c.id, c.name FROM dbo.odata_category c")]
    public static partial SqlSource<CategoryDto> Categories(SqlServerSession session);
}

public static class Program
{
    private static int MemberCount<T>() where T : IODataEntity<T> => T.EntityType.Members.Length;

    // Runs one endpoint's request delegate without a server, as routing would call it.
    private static async Task<(int Status, string Body)> GetAsync(WebApplication app, IReadOnlyList<RouteEndpoint> endpoints, string route, string query = "")
    {
        var endpoint = endpoints.Single(e => e.RoutePattern.RawText == route);
        using var scope = app.Services.CreateScope();
        var ctx = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        ctx.Request.QueryString = new QueryString(query);
        using var body = new MemoryStream();
        ctx.Response.Body = body;
        await endpoint.RequestDelegate!(ctx);
        return (ctx.Response.StatusCode, Encoding.UTF8.GetString(body.ToArray()));
    }

    // Hosting without a server: the service's endpoints, built as the first request would build them (which checks that
    // every navigation leads to a mapped entity set); $metadata; and requests the member table answers before any
    // database is asked: a valid one passes validation (and fails only at the database, which this test has none of).
    private static async Task<(int Endpoints, string Csdl, string Unknown, string Limit, int Valid)> HostAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddScoped(_ => new SqlServerSession(new SqlConnection()));
        await using var app = builder.Build();
        var odata = app.MapODataService<SqlServerSession>("/odata");
        odata.MapEntitySet("Items", (session, user) => ItemData.Items(session, 5m));
        odata.MapEntitySet("Categories", (session, _) => ItemData.Categories(session));
        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().ToList();
        var (_, csdl) = await GetAsync(app, endpoints, "/odata/$metadata");
        var unknown = await GetAsync(app, endpoints, "/odata/Items", "?$filter=Nope%20eq%201");
        var limit = await GetAsync(app, endpoints, "/odata/Items", "?$top=101");
        var valid = await GetAsync(app, endpoints, "/odata/Items",
            "?$filter=Price%20gt%205%20and%20Kind%20eq%20'Tool'%20and%20AddedAt%20ne%20null&$orderby=Price%20desc&$top=10&$select=Sku,Price&$count=true&$expand=Category");
        return (endpoints.Count, csdl, $"{unknown.Status} {unknown.Body}", $"{limit.Status} {limit.Body}", valid.Status);
    }

    public static async Task<int> Main()
    {
        // The SQL Server generator's SqlSource<T>: the base query's columns bound to the members, and its parameter.
        var source = ItemData.Items(new SqlServerSession(new SqlConnection()), 5m);
        var columns = string.Join(",", source.Description.Columns.Select(c => c.Member + "=" + c.Name));

        // The mapper's generator, in the same compilation.
        var mapper = new MapperConfiguration(cfg => cfg.AddProfile<SmokeProfile>()).CreateMapper();
        var summary = mapper.Map<ItemSummary>(new ItemDto { Sku = "S-1", Price = 2.5m });

        // The hosting: two entity sets (3 endpoints each) and the service's 2; the navigation's constraint in CSDL; the
        // OData generator's member table: mistakes are 400s, a valid query gets past validation.
        var (endpoints, csdl, unknown, limit, valid) = await HostAsync();
        var constraint = csdl.Contains("<ReferentialConstraint Property=\"CategoryId\" ReferencedProperty=\"Id\"/>", StringComparison.Ordinal)
            && csdl.Contains("<NavigationPropertyBinding Path=\"Category\" Target=\"Categories\"/>", StringComparison.Ordinal);

        if (MemberCount<ItemDto>() != 6 || !unknown.StartsWith("400 ", StringComparison.Ordinal) || !unknown.Contains("\"UnknownProperty\"", StringComparison.Ordinal)
            || !limit.StartsWith("400 ", StringComparison.Ordinal) || !limit.Contains("\"LimitExceeded\"", StringComparison.Ordinal) || valid == 400
            || columns != "Id=id,Sku=sku,Price=price,Kind=kind,AddedAt=added_at,CategoryId=category_id" || source.Parameters.Length != 1
            || summary.Sku != "S-1" || summary.Price != 2.5m || endpoints != 8 || !constraint)
        {
            Console.Error.WriteLine($"FAIL: {MemberCount<ItemDto>()} members, '{unknown}', '{limit}', valid {valid}, columns '{columns}', {source.Parameters.Length} parameter(s), mapped {summary.Sku} {summary.Price}, {endpoints} endpoints, CSDL:\n{csdl}");
            return 1;
        }

        Console.WriteLine($"ODATA SMOKE OK (built, {AppContext.TargetFrameworkName}): OData, SQL Server and mapper generators ran; MapODataService served $metadata");
        return 0;
    }
}
EOF
}

MAPPER="$WORK/mapper"
SQL="$WORK/sql"
PG="$WORK/pg"
ODATA="$WORK/odata"
write_mapper_consumer "$MAPPER"
write_sql_consumer "$SQL" "$FRAMEWORKS"
write_pg_consumer "$PG" "$FRAMEWORKS"
write_odata_consumer "$ODATA" "$FRAMEWORKS"
write_routing_consumers "$WORK/routing-both" ""
write_routing_consumers "$WORK/routing-private" 'PrivateAssets="all"'

echo "==> Mapper consumer: build and run"
(cd "$MAPPER" && dotnet run -c "$CONFIG") >"$WORK/mapper-run.log" 2>&1 || fail "mapper consumer failed: generator likely not delivered" "$WORK/mapper-run.log"
grep -q "SMOKE OK" "$WORK/mapper-run.log" || fail "mapper consumer did not print its success marker" "$WORK/mapper-run.log"
echo "    OK: direct + DI mapping work from the packaged generator"

echo "==> SQL consumer: each generator an analyzer exactly once, build and run ($FRAMEWORKS)"
for tfm in $(frameworks "$FRAMEWORKS"); do
  # -t:Build: without a target, -getItem reports after evaluation, before package analyzers are added.
  (cd "$SQL" && dotnet build -c "$CONFIG" -f "$tfm" -t:Build -getItem:Analyzer) >"$WORK/analyzers-$tfm.json" 2>&1 \
    || fail "SQL consumer build failed ($tfm)" "$WORK/analyzers-$tfm.json"
  for generator in OpenAutoMapper.Generator OpenAutoMapper.Sql.SqlServer.Generator; do
    count="$(grep -c "\"Filename\": \"$generator\"," "$WORK/analyzers-$tfm.json" || true)"
    [ "$count" = "1" ] || fail "$generator.dll is an analyzer $count times for $tfm (expected exactly once)" "$WORK/analyzers-$tfm.json"
  done
  (cd "$SQL" && dotnet run -c "$CONFIG" -f "$tfm" --no-build) >"$WORK/sql-run-$tfm.log" 2>&1 || fail "SQL consumer run failed ($tfm)" "$WORK/sql-run-$tfm.log"
  grep -q "SQL SMOKE OK (built" "$WORK/sql-run-$tfm.log" || fail "SQL consumer did not print its success marker ($tfm)" "$WORK/sql-run-$tfm.log"
done
echo "    OK: both generators once, generated SQL code compiles warning-free and runs on $FRAMEWORKS"

echo "==> PostgreSQL consumer: its generator an analyzer exactly once, build and run ($FRAMEWORKS)"
for tfm in $(frameworks "$FRAMEWORKS"); do
  (cd "$PG" && dotnet build -c "$CONFIG" -f "$tfm" -t:Build -getItem:Analyzer) >"$WORK/pg-analyzers-$tfm.json" 2>&1 \
    || fail "PostgreSQL consumer build failed ($tfm)" "$WORK/pg-analyzers-$tfm.json"
  count="$(grep -c "\"Filename\": \"OpenAutoMapper.Sql.Postgres.Generator\"," "$WORK/pg-analyzers-$tfm.json" || true)"
  [ "$count" = "1" ] || fail "OpenAutoMapper.Sql.Postgres.Generator.dll is an analyzer $count times for $tfm (expected exactly once)" "$WORK/pg-analyzers-$tfm.json"
  (cd "$PG" && dotnet build -c "$CONFIG" -f "$tfm" --no-incremental) >"$WORK/pg-build-$tfm.log" 2>&1 || fail "PostgreSQL consumer rebuild failed ($tfm)" "$WORK/pg-build-$tfm.log"
  grep -q "OMSQL021" "$WORK/pg-build-$tfm.log" || fail "the PostgreSQL generator did not run ($tfm): no OMSQL021" "$WORK/pg-build-$tfm.log"
  (cd "$PG" && dotnet run -c "$CONFIG" -f "$tfm" --no-build) >"$WORK/pg-run-$tfm.log" 2>&1 || fail "PostgreSQL consumer run failed ($tfm)" "$WORK/pg-run-$tfm.log"
  grep -q "PG SMOKE OK (built)" "$WORK/pg-run-$tfm.log" || fail "PostgreSQL consumer did not print its success marker ($tfm)" "$WORK/pg-run-$tfm.log"
done
echo "    OK: the PostgreSQL generator once, generated code compiles warning-free and runs on $FRAMEWORKS"

# oam builds with OamSqlPrepare=true (OMSQL021 a warning); the ordinary build after it must not reuse that output.
echo "==> PostgreSQL: oam's OMSQL021 exemption ends with its build"
STRICT="$WORK/pg-strict"
tfm="${FRAMEWORKS%%;*}"
cp -R "$PG" "$STRICT" && rm -rf "$STRICT/bin" "$STRICT/obj"
sed -i.bak 's/;OMSQL021</</' "$STRICT/pg-consumer.csproj"
if (cd "$STRICT" && dotnet build -c "$CONFIG" -f "$tfm") >"$WORK/pg-strict-1.log" 2>&1; then
  fail "an undescribed query built under warnings-as-errors; expected OMSQL021 as an error" "$WORK/pg-strict-1.log"
fi
(cd "$STRICT" && dotnet build -c "$CONFIG" -f "$tfm" -p:OamSqlPrepare=true) >"$WORK/pg-strict-2.log" 2>&1 \
  || fail "with OamSqlPrepare=true, OMSQL021 should stay a warning" "$WORK/pg-strict-2.log"
if (cd "$STRICT" && dotnet build -c "$CONFIG" -f "$tfm") >"$WORK/pg-strict-3.log" 2>&1; then
  fail "the ordinary build after an OamSqlPrepare build let OMSQL021 through (it reused that build's output)" "$WORK/pg-strict-3.log"
fi
echo "    OK: OMSQL021 an error, a warning with OamSqlPrepare=true, an error again in the next ordinary build"

# A multi-line SQL literal checked out with CRLF must match a description prepared with LF (without exempting OMSQL021).
echo "==> PostgreSQL: CRLF multi-line SQL matches LF-prepared description"
PG_CRLF="$WORK/pg-crlf"
mkdir -p "$PG_CRLF"
cp "$STRICT/pg-consumer.csproj" "$PG_CRLF/pg-crlf.csproj"
printf '%s\r\n' \
  'using OpenAutoMapper.Sql;' \
  'namespace PgCrlf;' \
  'public static partial class Queries' \
  '{' \
  '    [Sql("""' \
  '        select sku' \
  '        from shop.item' \
  '        where sku = @sku' \
  '        """)]' \
  '    public static partial Task<string?> FindSkuAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);' \
  '}' \
  'public static class Program { public static int Main() => 0; }' \
  > "$PG_CRLF/Program.cs"
cat > "$PG_CRLF/SqlDescriptions.cs" <<'EOF'
using OpenAutoMapper.Sql;

[assembly: SqlDescribed(@"PgCrlf.Queries.FindSkuAsync", @"79d07efaae64fd19",
    ColumnNames = new string[] { @"sku" },
    ColumnTypes = new string[] { @"character varying" },
    ColumnNullability = new string[] { @"not null" })]
EOF
(cd "$PG_CRLF" && dotnet build -c "$CONFIG" -f "$tfm") >"$WORK/pg-crlf.log" 2>&1 \
  || fail "a CRLF multi-line query failed to match its LF description under warnings-as-errors" "$WORK/pg-crlf.log"
echo "    OK: CRLF multi-line SQL matches LF-prepared description cleanly"

echo "==> OData consumer: the hosting package brings the OData generator; three generators once each, build and run ($FRAMEWORKS)"
for tfm in $(frameworks "$FRAMEWORKS"); do
  (cd "$ODATA" && dotnet build -c "$CONFIG" -f "$tfm" -t:Build -getItem:Analyzer) >"$WORK/odata-analyzers-$tfm.json" 2>&1 \
    || fail "OData consumer build failed ($tfm)" "$WORK/odata-analyzers-$tfm.json"
  for generator in OpenAutoMapper.OData.Generator OpenAutoMapper.Generator OpenAutoMapper.Sql.SqlServer.Generator; do
    count="$(grep -c "\"Filename\": \"$generator\"," "$WORK/odata-analyzers-$tfm.json" || true)"
    [ "$count" = "1" ] || fail "$generator.dll is an analyzer $count times for $tfm (expected exactly once)" "$WORK/odata-analyzers-$tfm.json"
  done
  (cd "$ODATA" && dotnet run -c "$CONFIG" -f "$tfm" --no-build) >"$WORK/odata-run-$tfm.log" 2>&1 || fail "OData consumer run failed ($tfm)" "$WORK/odata-run-$tfm.log"
  grep -q "ODATA SMOKE OK (built" "$WORK/odata-run-$tfm.log" || fail "OData consumer did not print its success marker ($tfm)" "$WORK/odata-run-$tfm.log"
done
echo "    OK: the OData generator arrives through OpenAutoMapper.OData.AspNetCore; OData, SQL Server and mapper generators once each, warning-free, run on $FRAMEWORKS"

echo "==> Both SQL generators: a library on one provider, an app on the other"
if (cd "$WORK/routing-both/App" && dotnet build -c "$CONFIG") >"$WORK/routing-both.log" 2>&1; then
  fail "an ISqlSession method with both generators built; expected OMSQL022" "$WORK/routing-both.log"
fi
grep -q "error OMSQL022" "$WORK/routing-both.log" || fail "expected OMSQL022 (ambiguous provider)" "$WORK/routing-both.log"
if grep -q "error CS8795" "$WORK/routing-both.log"; then fail "a method was left without a body" "$WORK/routing-both.log"; fi
(cd "$WORK/routing-private/App" && dotnet build -c "$CONFIG") >"$WORK/routing-private.log" 2>&1 \
  || fail "with the library's PostgreSQL reference private, the app should build with SQL Server's generator alone" "$WORK/routing-private.log"
echo "    OK: OMSQL022 when both generators reach a project; PrivateAssets=\"all\" keeps a library's generator to itself"

# ---------------------------------------------------------------------------------------------------------------
echo "==> The oam tool: install from the feed, start, check consumers"
TOOLS="$WORK/tools"
dotnet tool install OpenAutoMapper.Cli --version "$PKG_VERSION" --tool-path "$TOOLS" --configfile "$WORK/nuget.config" >"$WORK/tool.log" 2>&1 \
  || fail "dotnet tool install OpenAutoMapper.Cli failed" "$WORK/tool.log"
oam() { "$TOOLS/oam" "$@"; }

TOOL_VERSION="$(oam --version | tr -d '\r')"
case "$TOOL_VERSION" in
  "$PKG_VERSION" | "$PKG_VERSION+"*) ;;
  *) fail "oam --version printed '$TOOL_VERSION'; the package is $PKG_VERSION (assemblies built without the package version?)" ;;
esac
oam sql --help >"$WORK/oam.log" 2>&1 && grep -q "scaffold" "$WORK/oam.log" || fail "oam did not start or lacks its commands" "$WORK/oam.log"
if oam sql scaffold --connection-env OAM_SMOKE_NOT_SET >"$WORK/oam-error.log" 2>&1 || ! grep -q "OAM_SMOKE_NOT_SET is not set" "$WORK/oam-error.log"; then
  fail "oam did not report a missing connection as expected" "$WORK/oam-error.log"
fi

# oam doctor on real package consumers: the generators arrive from the packages during the build.
oam doctor --project "$MAPPER" >"$WORK/doctor-mapper.log" 2>&1 && grep -q "ok: OpenAutoMapper.Generator.dll is an analyzer once" "$WORK/doctor-mapper.log" \
  || fail "oam doctor did not find the packaged mapper generator exactly once" "$WORK/doctor-mapper.log"
for tfm in "" "net11.0"; do
  args=(doctor --project "$SQL")
  [ -z "$tfm" ] || args+=(--framework "$tfm")
  oam "${args[@]}" >"$WORK/doctor-sql.log" 2>&1 || fail "oam doctor found problems in the SQL consumer ${tfm:-(first framework)}" "$WORK/doctor-sql.log"
  for expected in "ok: OpenAutoMapper.Generator.dll is an analyzer once" "ok: OpenAutoMapper.Sql.SqlServer.Generator.dll is an analyzer once" \
    "ok: the SQL generator carries its own T-SQL parser (merged)." "ok: OpenAutoMapper packages share version $PKG_VERSION." \
    "ok: table metadata for 1 table(s) and view(s), none declared twice." "No problems found."; do
    grep -qF "$expected" "$WORK/doctor-sql.log" || fail "oam doctor on the SQL consumer ${tfm:-(first framework)} lacks '$expected'" "$WORK/doctor-sql.log"
  done
done

# oam sql verify's build path: build the consumer, read its registry without loading it. The mapper consumer
# registers nothing, so verify stops before connecting.
if env OAM_SMOKE_CONNECTION_UNUSED="Server=127.0.0.1,1;Password=not-used" "$TOOLS/oam" sql verify --project "$MAPPER" --connection-env OAM_SMOKE_CONNECTION_UNUSED >"$WORK/verify-mapper.log" 2>&1 \
  || ! grep -q "register no queries" "$WORK/verify-mapper.log"; then
  fail "oam sql verify did not build and read the mapper consumer as expected" "$WORK/verify-mapper.log"
fi
echo "    OK: oam $TOOL_VERSION installs, starts, reports errors, checks wiring, reads built projects"

# ---------------------------------------------------------------------------------------------------------------
sqlcmd() { SQLCMDPASSWORD="$SQL_PASSWORD" docker exec -e SQLCMDPASSWORD "$SQL_CONTAINER" /opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -b "$@"; }
expect_exit() {
  local expected="$1" log="$2"; shift 2
  local code=0
  "$@" >"$log" 2>&1 || code=$?
  [ "$code" = "$expected" ] || fail "expected exit $expected, got $code: $*" "$log"
}

if [ "${SMOKE_SQL:-0}" = "1" ]; then
  echo "==> Against SQL Server ($SQL_IMAGE)"
  SQL_PASSWORD="Oam-$(openssl rand -hex 12)"
  SQL_CONTAINER="oam-smoke-$$"
  MSSQL_SA_PASSWORD="$SQL_PASSWORD" docker run -d --name "$SQL_CONTAINER" -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD -p 127.0.0.1::1433 "$SQL_IMAGE" >/dev/null \
    || fail "could not start the SQL Server container"
  for _ in $(seq 1 60); do
    if sqlcmd -l 2 -Q "SELECT 1" >/dev/null 2>&1; then break; fi
    sleep 2
  done
  sqlcmd -Q "CREATE DATABASE OamSmoke;" >/dev/null || fail "SQL Server did not start, or the database could not be created"
  sqlcmd -d OamSmoke -Q "CREATE TABLE dbo.SmokeItem (
    SmokeItemId int IDENTITY(1,1) NOT NULL CONSTRAINT PK_SmokeItem PRIMARY KEY,
    Sku varchar(20) NOT NULL CONSTRAINT UQ_SmokeItem_Sku UNIQUE,
    Name nvarchar(100) NULL,
    Price decimal(10,2) NOT NULL,
    RV rowversion NOT NULL);" >/dev/null || fail "could not create the smoke table"
  PORT="$(docker port "$SQL_CONTAINER" 1433/tcp | head -1 | sed 's/.*://')"
  export OAM_SMOKE_CONNECTION="Server=127.0.0.1,$PORT;User Id=sa;Password=$SQL_PASSWORD;TrustServerCertificate=true;Initial Catalog=OamSmoke"

  expect_exit 0 "$WORK/verify-types.log" oam sql scaffold --verify-types --output "$SQL/Data" --connection-env OAM_SMOKE_CONNECTION
  for tfm in "net8.0" "net11.0"; do
    expect_exit 0 "$WORK/verify-$tfm.log" oam sql verify --project "$SQL" --framework "$tfm" --connection-env OAM_SMOKE_CONNECTION
    grep -q "6 checked: 6 passed, 0 failed, 0 not checked." "$WORK/verify-$tfm.log" || fail "oam sql verify ($tfm) did not check the 5 queries and the table" "$WORK/verify-$tfm.log"
  done
  for tfm in $(frameworks "$FRAMEWORKS"); do
    (cd "$SQL" && dotnet run -c "$CONFIG" -f "$tfm" --no-build -- database) >"$WORK/sql-db-$tfm.log" 2>&1 || fail "SQL consumer failed against the database ($tfm)" "$WORK/sql-db-$tfm.log"
    grep -q "SQL SMOKE OK (database" "$WORK/sql-db-$tfm.log" || fail "SQL consumer did not print its database marker ($tfm)" "$WORK/sql-db-$tfm.log"
  done

  # Drift: the column the metadata says is nvarchar becomes varchar. Both checks must now fail with exit 1.
  sqlcmd -d OamSmoke -Q "ALTER TABLE dbo.SmokeItem ALTER COLUMN Name varchar(100) NULL;" >/dev/null || fail "could not alter the smoke table"
  expect_exit 1 "$WORK/verify-drift.log" oam sql verify --project "$SQL" --no-build --connection-env OAM_SMOKE_CONNECTION
  expect_exit 1 "$WORK/verify-types-drift.log" oam sql scaffold --verify-types --output "$SQL/Data" --connection-env OAM_SMOKE_CONNECTION
  echo "    OK: scaffold --verify-types and verify pass, the consumer runs on $FRAMEWORKS, and a changed column fails both checks"
else
  # No database here: verify must still build and read the SQL consumer, then report it couldn't check (exit 2).
  expect_exit 2 "$WORK/verify-sql.log" env OAM_SMOKE_UNREACHABLE="Server=127.0.0.1,1;User Id=sa;Password=not-used;Connect Timeout=3" \
    "$TOOLS/oam" sql verify --project "$SQL" --connection-env OAM_SMOKE_UNREACHABLE
  grep -q "Checking sql-consumer.dll: 5 queries, 1 table(s) and view(s)" "$WORK/verify-sql.log" || fail "oam sql verify did not read the SQL consumer" "$WORK/verify-sql.log"
  # Exit 2 must come from the unreachable server, not from the tool's SqlClient failing to load on this OS.
  if grep -qE "DllNotFoundException|TypeInitializationException|PlatformNotSupportedException|FileNotFoundException|BadImageFormatException" "$WORK/verify-sql.log"; then
    fail "oam sql verify failed to load a dependency instead of failing to connect" "$WORK/verify-sql.log"
  fi
  echo "    OK: oam sql verify builds and reads the SQL consumer (no database on this lane)"
fi

# ---------------------------------------------------------------------------------------------------------------
if [ -n "${SMOKE_OLDEST_SDK:-}" ]; then
  echo "==> The oldest supported SDK, $SMOKE_OLDEST_SDK: build and run the mapper, SQL and OData consumers ($OLDEST_FRAMEWORKS)"
  OLD="$WORK/oldest-sdk"
  mkdir -p "$OLD"
  printf '{ "sdk": { "version": "%s", "rollForward": "disable" } }\n' "$SMOKE_OLDEST_SDK" > "$OLD/global.json"
  ACTUAL_SDK="$(cd "$OLD" && dotnet --version | tr -d '\r')"
  [ "$ACTUAL_SDK" = "$SMOKE_OLDEST_SDK" ] || fail "the SDK in $OLD is $ACTUAL_SDK, not $SMOKE_OLDEST_SDK (is it installed?)"
  write_mapper_consumer "$OLD/mapper"
  write_sql_consumer "$OLD/sql" "$OLDEST_FRAMEWORKS"
  write_odata_consumer "$OLD/odata" "$OLDEST_FRAMEWORKS"
  (cd "$OLD/mapper" && dotnet run -c "$CONFIG") >"$WORK/old-mapper.log" 2>&1 || fail "mapper consumer failed on SDK $SMOKE_OLDEST_SDK" "$WORK/old-mapper.log"
  grep -q "SMOKE OK" "$WORK/old-mapper.log" || fail "mapper consumer printed no success marker on SDK $SMOKE_OLDEST_SDK" "$WORK/old-mapper.log"
  for tfm in $(frameworks "$OLDEST_FRAMEWORKS"); do
    (cd "$OLD/sql" && dotnet run -c "$CONFIG" -f "$tfm") >"$WORK/old-sql-$tfm.log" 2>&1 || fail "SQL consumer failed on SDK $SMOKE_OLDEST_SDK ($tfm)" "$WORK/old-sql-$tfm.log"
    grep -q "SQL SMOKE OK (built" "$WORK/old-sql-$tfm.log" || fail "SQL consumer printed no success marker on SDK $SMOKE_OLDEST_SDK ($tfm)" "$WORK/old-sql-$tfm.log"
    (cd "$OLD/odata" && dotnet run -c "$CONFIG" -f "$tfm") >"$WORK/old-odata-$tfm.log" 2>&1 || fail "OData consumer failed on SDK $SMOKE_OLDEST_SDK ($tfm)" "$WORK/old-odata-$tfm.log"
    grep -q "ODATA SMOKE OK (built" "$WORK/old-odata-$tfm.log" || fail "OData consumer printed no success marker on SDK $SMOKE_OLDEST_SDK ($tfm)" "$WORK/old-odata-$tfm.log"
  done
  echo "    OK: the mapper, SQL and OData consumers build warning-free and run with SDK $SMOKE_OLDEST_SDK"
fi

if [ -n "${SMOKE_TOO_OLD_SDK:-}" ]; then
  # Its compiler can't load the generators and would only warn (CS9057), building without generated code; the
  # packages' compiler check (eng/packaging/compiler-check.targets) must stop the build instead.
  echo "==> An SDK too old for the generators, $SMOKE_TOO_OLD_SDK: the build must stop with OM0001"
  OLDER="$WORK/too-old-sdk"
  mkdir -p "$OLDER"
  printf '{ "sdk": { "version": "%s", "rollForward": "disable" } }\n' "$SMOKE_TOO_OLD_SDK" > "$OLDER/global.json"
  ACTUAL_SDK="$(cd "$OLDER" && dotnet --version | tr -d '\r')"
  [ "$ACTUAL_SDK" = "$SMOKE_TOO_OLD_SDK" ] || fail "the SDK in $OLDER is $ACTUAL_SDK, not $SMOKE_TOO_OLD_SDK (is it installed?)"
  write_mapper_consumer "$OLDER/mapper" net8.0
  write_sql_consumer "$OLDER/sql" net8.0
  # Only the OData hosting package: OM0001 must reach it through OpenAutoMapper.OData's buildTransitive targets.
  write_odata_consumer "$OLDER/odata" net8.0 odata-only
  for consumer in mapper sql odata; do
    if (cd "$OLDER/$consumer" && dotnet build -c "$CONFIG") >"$WORK/too-old-$consumer.log" 2>&1; then
      fail "the $consumer consumer built on SDK $SMOKE_TOO_OLD_SDK, which can't load the generators" "$WORK/too-old-$consumer.log"
    fi
    grep -q "error OM0001" "$WORK/too-old-$consumer.log" || fail "the $consumer consumer failed on SDK $SMOKE_TOO_OLD_SDK without OM0001" "$WORK/too-old-$consumer.log"
  done
  echo "    OK: SDK $SMOKE_TOO_OLD_SDK stops the mapper, SQL and OData consumers with OM0001 instead of building without generated code"
fi

echo "==> PASS: packaged-consumer smoke test succeeded ($PKG_VERSION)"
