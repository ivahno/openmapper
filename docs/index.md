---
layout: default
title: Home
nav_order: 1
---

# OpenAutoMapper Documentation

Welcome to the OpenAutoMapper documentation. OpenAutoMapper is a Native AOT-first, high-performance object mapper for .NET, powered by Roslyn source generators.

> **New in 1.3:** [OData](odata.md) over view models: `$filter`, `$orderby`, `$expand`, `$apply`, paging and `$metadata`, composed as parameterized SQL around a build-time-checked `[Sql]` query and served by a minimal API that publishes with Native AOT.
>
> **New in 1.2:** [PostgreSQL](postgres.md) (`OpenAutoMapper.Sql.Postgres`): queries checked at build time against what PostgreSQL itself describes, Native AOT with Npgsql. Since 1.1: [SQL Mapping](sql.md), build-time SQL without an ORM, and [the `oam` tool](cli.md).

## Why OpenAutoMapper?

Traditional object mappers like AutoMapper rely on runtime reflection and `Expression.Compile()` to generate mapping code. This works well in classic .NET scenarios, but breaks under Native AOT compilation and introduces runtime overhead for configuration and per-map execution.

OpenAutoMapper solves this by shifting all mapping code generation to compile time using a Roslyn incremental source generator. The result is:

- **Zero runtime reflection** — mapping code is plain C# emitted during compilation
- **Full Native AOT compatibility** — works with `PublishAot=true` and `TrimMode=full`
- **Identical API** — if you know AutoMapper, you already know OpenAutoMapper
- **Compile-time diagnostics** — misconfiguration is reported as compiler warnings, not runtime exceptions

## Getting Started

The fastest way to get started is to install the NuGet package and create your first mapping:

```bash
dotnet add package OpenAutoMapper
```

```csharp
using OpenAutoMapper;

public class UserProfile : Profile
{
    public UserProfile()
    {
        CreateMap<User, UserDto>();
    }
}

// Configure and map
var config = new MapperConfiguration(cfg =>
{
    cfg.AddProfile<UserProfile>();
});

var mapper = config.CreateMapper();
var dto = mapper.Map<UserDto>(user);
```

For a detailed walkthrough, see the [Getting Started guide](getting-started.md).

## Documentation Overview

| Guide | Description |
|---|---|
| [Getting Started](getting-started.md) | Installation, first mapping, Profile setup, DI registration |
| [Configuration](configuration.md) | CreateMap, ForMember, ForPath, Ignore, Condition, and more |
| [Collections](collections.md) | Mapping lists, arrays, IEnumerable, HashSet |
| [Projections](projections.md) | CreateProjection, ProjectTo with EF Core |
| [Advanced](advanced.md) | Polymorphism, circular references, MaxDepth, custom resolvers |
| [Migration from AutoMapper](migration-from-automapper.md) | Step-by-step migration guide |
| [AOT Guide](aot-guide.md) | Native AOT setup and constraints |
| [Diagnostics](diagnostics.md) | Full catalog of OM-series diagnostic codes |
| [SQL Mapping](sql.md) | Build-time SQL mapping without an ORM: `[Sql]` methods, schema checks |
| [The oam Tool](cli.md) | Scaffolding table metadata and row types, schema checks, wiring checks |

## Architecture

OpenAutoMapper is composed of four packages and a source generator:

```
OpenAutoMapper.Abstractions (netstandard2.0; net8.0; net10.0; net11.0)
    Interfaces, attributes, base types. Zero NuGet dependencies.
        |
OpenAutoMapper.Core (net8.0; net10.0; net11.0)
    Profile, MapperConfiguration, fluent API implementation.
        |
OpenAutoMapper.Generator (netstandard2.0, not a package of its own)
    Roslyn incremental source generator. Emits mapping code at compile time.
        |
OpenAutoMapper (net8.0; net10.0; net11.0)
    Meta-package: bundles Core + Generator (as analyzer).
        |
OpenAutoMapper.DependencyInjection (net8.0; net10.0; net11.0)
    AddAutoMapper() / AddOpenAutoMapper() extension methods.
```

Install `OpenAutoMapper` to get everything except DI. Add `OpenAutoMapper.DependencyInjection` if you use `Microsoft.Extensions.DependencyInjection`.

For SQL mapping without an ORM, `OpenAutoMapper.Sql.SqlServer` (with `OpenAutoMapper.Sql`), `OpenAutoMapper.Sql.Testing` and the `oam` tool (`OpenAutoMapper.Cli`) are separate packages; see [SQL Mapping](sql.md).
