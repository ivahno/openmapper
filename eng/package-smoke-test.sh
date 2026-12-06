#!/usr/bin/env bash
#
# Packaged-consumer smoke test.
#
# Packs the real NuGet packages, installs them into a throwaway consumer project,
# and asserts that the source generator is actually DELIVERED and RUNS — i.e. that
# `dotnet add package OpenAutoMapper` produces working mapping code, and that
# resolving IMapper through the DI package works.
#
# This is the test that would have caught the 1.0.0 packaging bug (generator never
# shipped to consumers) and the DI factory bug (MapperFactoryWithServiceCtor never
# registered, so IMapper resolution threw). The in-repo test projects do NOT wire
# the generator as an analyzer the way a real consumer does, so they cannot catch
# these regressions.
#
# Usage: eng/package-smoke-test.sh
# Requires: dotnet SDK on PATH. Network access to nuget.org (for the BCL packages).

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
WORK="$(mktemp -d)"
FEED="$WORK/feed"
CONSUMER="$WORK/consumer"
CONFIG="${CONFIGURATION:-Release}"
trap 'rm -rf "$WORK"' EXIT

echo "==> Building solution, then packing to local feed: $FEED"
mkdir -p "$FEED"
# Build once, then pack with --no-build through the same script release.yml uses
# (eng/pack-and-verify.sh), which also asserts the analyzer is in the meta-package.
if ! dotnet build "$REPO_ROOT/OpenAutoMapper.slnx" -c "$CONFIG" >/dev/null; then
  echo "FAIL: solution build failed"
  exit 1
fi
if ! CONFIGURATION="$CONFIG" "$REPO_ROOT/eng/pack-and-verify.sh" "$FEED"; then
  echo "FAIL: pack-and-verify failed"
  exit 1
fi

PKG_VERSION="$(ls "$FEED"/OpenAutoMapper.[0-9]*.nupkg 2>/dev/null | head -1 | sed -E 's/.*OpenAutoMapper\.([0-9][^/]*)\.nupkg/\1/')"
if [ -z "$PKG_VERSION" ]; then
  echo "FAIL: OpenAutoMapper package was not produced in $FEED"
  ls -la "$FEED" || true
  exit 1
fi
echo "==> Packed version: $PKG_VERSION"

echo "==> Creating consumer project: $CONSUMER"
mkdir -p "$CONSUMER"
cat > "$CONSUMER/nuget.config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$FEED" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
EOF

cat > "$CONSUMER/consumer.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <!-- Single install must deliver the generator (1.0.0 packaging bug). -->
    <PackageReference Include="OpenAutoMapper" Version="$PKG_VERSION" />
    <!-- DI-only install must also deliver the generator transitively. -->
    <PackageReference Include="OpenAutoMapper.DependencyInjection" Version="$PKG_VERSION" />
    <PackageReference Include="Microsoft.Extensions.DependencyInjection" Version="10.0.0" />
  </ItemGroup>
</Project>
EOF

cat > "$CONSUMER/Program.cs" <<'EOF'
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

        // 2) DI flow — resolving IMapper exercises CreateMapper(serviceCtor).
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

echo "==> Building and running consumer (generator must run as a real analyzer)"
cd "$CONSUMER"
if ! dotnet run -c "$CONFIG" 2>&1 | tee "$WORK/run.log"; then
  echo "FAIL: consumer run failed — generator likely not delivered"
  exit 1
fi

if ! grep -q "SMOKE OK" "$WORK/run.log"; then
  echo "FAIL: consumer did not print success marker"
  exit 1
fi

# The oam tool must install from the package and start (its own dependencies, SqlClient included, load).
echo "==> Installing the oam tool from the local feed and starting it"
TOOLS="$WORK/tools"
if ! dotnet tool install OpenAutoMapper.Cli --version "$PKG_VERSION" --tool-path "$TOOLS" --add-source "$FEED" >"$WORK/tool.log" 2>&1; then
  echo "FAIL: dotnet tool install OpenAutoMapper.Cli failed"
  cat "$WORK/tool.log"
  exit 1
fi
if ! "$TOOLS/oam" sql --help >"$WORK/oam.log" 2>&1 || ! grep -q "scaffold" "$WORK/oam.log"; then
  echo "FAIL: the installed oam tool did not start or lacks its commands"
  cat "$WORK/oam.log"
  exit 1
fi
if "$TOOLS/oam" sql scaffold --connection-env OAM_SMOKE_NOT_SET >"$WORK/oam-error.log" 2>&1 || ! grep -q "OAM_SMOKE_NOT_SET is not set" "$WORK/oam-error.log"; then
  echo "FAIL: oam did not report a missing connection as expected"
  cat "$WORK/oam-error.log"
  exit 1
fi
# The real build path of `oam sql verify`: build the consumer, read it without loading it. It registers no
# queries, so this stops before connecting (the variable only has to be set).
if OAM_SMOKE_CONNECTION="Server=127.0.0.1,1;Password=not-used" "$TOOLS/oam" sql verify --project "$CONSUMER" --connection-env OAM_SMOKE_CONNECTION >"$WORK/oam-verify.log" 2>&1 \
  || ! grep -q "register no queries" "$WORK/oam-verify.log"; then
  echo "FAIL: oam sql verify did not build and read the consumer as expected"
  cat "$WORK/oam-verify.log"
  exit 1
fi
# oam doctor on a real package consumer: the mapper generator arrives from the package during the build.
if ! "$TOOLS/oam" doctor --project "$CONSUMER" >"$WORK/oam-doctor.log" 2>&1 \
  || ! grep -q "ok: OpenAutoMapper.Generator.dll is an analyzer once" "$WORK/oam-doctor.log"; then
  echo "FAIL: oam doctor did not find the packaged generator exactly once"
  cat "$WORK/oam-doctor.log"
  exit 1
fi
echo "    OK: oam installs, starts, reports errors, reads a built project and checks its wiring"

echo "==> PASS: packaged-consumer smoke test succeeded"
