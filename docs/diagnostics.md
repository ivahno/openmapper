---
layout: default
title: Diagnostics
nav_order: 9
---

# Diagnostics Reference

OpenAutoMapper uses Roslyn analyzer diagnostics to report mapping issues at compile time. All diagnostics use the `OM` prefix followed by a four-digit code.

## Diagnostic Severity Levels

| Severity | Meaning |
|---|---|
| **Error** | The mapping cannot be generated. The build will fail. |
| **Warning** | The mapping will be generated, but there may be a problem. |
| **Info** | Informational message about the mapping. |

## OM0001: Compiler too old for the source generators

**Severity:** Error (a build error from the `OpenAutoMapper` and `OpenAutoMapper.Sql.SqlServer` packages, before compilation, under `dotnet build`)

The generators are built against the C# compiler of the .NET SDK 9.0.300 (Roslyn 4.14). An older compiler can't
load them and only warns (CS9057), so without this check the build would succeed with no generated code: the mapper
would throw "No mapper factory registered" at runtime and `[Sql]` methods would have no bodies. The check runs under
the `dotnet` CLI, where the compiler is the SDK's; Visual Studio builds with its own compiler (17.14 or later is new
enough).

**Fix:** build with the .NET SDK 10.0.100 or later. If a `global.json` pins an older SDK, update it.

## OM1001: Source type unknown at compile time

**Severity:** Error

**Description:** The source type in a `CreateMap` call could not be resolved at compile time. This typically happens when using `object`, `dynamic`, or an unresolved generic type parameter as the source.

**Example (triggers diagnostic):**

```csharp
// OM1001: Cannot determine source type at compile time
cfg.CreateMap<object, Dest>();
```

**Fix:** Use a concrete source type:

```csharp
cfg.CreateMap<Source, Dest>();
```

---

## OM1002: Destination type unknown at compile time

**Severity:** Error

**Description:** The destination type in a `CreateMap` call could not be resolved at compile time.

**Example (triggers diagnostic):**

```csharp
// OM1002: Cannot determine destination type at compile time
cfg.CreateMap<Source, object>();
```

**Fix:** Use a concrete destination type:

```csharp
cfg.CreateMap<Source, Dest>();
```

---

## OM1003: Open generic mapping not supported

**Severity:** Error

**Description:** OpenAutoMapper does not support open generic mappings because the source generator requires concrete type information to emit mapping code.

**Example (triggers diagnostic):**

```csharp
// OM1003: Open generic mappings are not supported
cfg.CreateMap(typeof(Wrapper<>), typeof(WrapperDto<>));
```

**Fix:** Create explicit mappings for each concrete generic type:

```csharp
cfg.CreateMap<Wrapper<int>, WrapperDto<int>>();
cfg.CreateMap<Wrapper<string>, WrapperDto<string>>();
cfg.CreateMap<Wrapper<Order>, WrapperDto<OrderDto>>();
```

---

## OM1004: Interface destination type not supported

**Severity:** Error

**Description:** The destination type is an interface. The source generator cannot instantiate an interface — it needs a concrete type to emit `new TDestination()`.

**Example (triggers diagnostic):**

```csharp
// OM1004: Cannot map to interface type 'IOrderDto'
cfg.CreateMap<Order, IOrderDto>();
```

**Fix:** Map to a concrete class that implements the interface:

```csharp
cfg.CreateMap<Order, OrderDto>();  // OrderDto : IOrderDto
```

---

## OM1010: Unmapped destination property

**Severity:** Warning

**Description:** A property on the destination type has no corresponding source property (by name) and no explicit configuration (`ForMember`, `MapFrom`, `Ignore`).

**Example (triggers diagnostic):**

```csharp
public class Source
{
    public int Id { get; set; }
    public string Name { get; set; }
}

public class Dest
{
    public int Id { get; set; }
    public string Name { get; set; }
    public string DisplayName { get; set; }  // OM1010: No matching source property
}

cfg.CreateMap<Source, Dest>();
```

**Fix (option 1):** Add a `ForMember` configuration:

```csharp
cfg.CreateMap<Source, Dest>()
    .ForMember(d => d.DisplayName, opt => opt.MapFrom(s => s.Name));
```

**Fix (option 2):** Ignore the property:

```csharp
cfg.CreateMap<Source, Dest>()
    .Ignore(d => d.DisplayName);
```

**Fix (option 3):** Use `MemberList.None` to skip validation:

```csharp
cfg.CreateMap<Source, Dest>(MemberList.None);
```

---

## OM1011: Sensitive property mapped without explicit configuration

**Severity:** Warning

**Description:** A source property marked with `[SensitiveProperty]` is being mapped to the destination without explicit `ForMember` configuration. This is a safety check to prevent accidental exposure of sensitive data (e.g., passwords, SSNs, tokens).

**Example (triggers diagnostic):**

```csharp
public class User
{
    public int Id { get; set; }
    public string Name { get; set; }

    [SensitiveProperty]
    public string PasswordHash { get; set; }  // Sensitive!
}

public class UserDto
{
    public int Id { get; set; }
    public string Name { get; set; }
    public string PasswordHash { get; set; }  // OM1011: Mapped without explicit config
}

cfg.CreateMap<User, UserDto>();
```

**Fix (option 1):** Explicitly ignore the property:

```csharp
cfg.CreateMap<User, UserDto>()
    .Ignore(d => d.PasswordHash);
```

**Fix (option 2):** Explicitly map the property (acknowledging the sensitivity):

```csharp
cfg.CreateMap<User, UserDto>()
    .ForMember(d => d.PasswordHash, opt => opt.MapFrom(s => s.PasswordHash));
```

**Fix (option 3):** Remove the property from the destination type entirely.

---

---

## OM1020: Invalid MaxDepth value

**Severity:** Error

**Description:** The `MaxDepth` value must be a positive integer.

---

## OM1021: Include type mismatch

**Severity:** Error

**Description:** The type specified in `Include<TDerived, TDerivedDest>()` does not inherit from the base source type.

---

## OM1022: IncludeBase type mismatch

**Severity:** Error

**Description:** No matching base mapping was found for `IncludeBase<TBase, TBaseDest>()`.

---

## OM1030: Circular reference detected

**Severity:** Info

**Description:** A circular reference was detected between mapped types. Depth tracking code will be emitted using the configured `MaxDepth` (default 10).

---

## OM1050: No matching constructor

**Severity:** Error

**Description:** The destination type has no parameterless constructor and no constructor whose parameters all match source properties by name. This blocks code generation for the type pair.

**Fix (option 1):** Add a parameterless constructor to the destination type.

**Fix (option 2):** Use `ForCtorParam()` to explicitly map constructor parameters:

```csharp
CreateMap<Source, Dest>()
    .ForCtorParam("id", opt => opt.MapFrom(s => s.Id));
```

---

## OM1051: Constructor parameter not found

**Severity:** Warning

**Description:** A `ForCtorParam("name")` configuration specifies a parameter name that does not exist on any public constructor of the destination type.

**Fix:** Check the constructor parameter name matches exactly (case-insensitive).

---

## OM1060: MapFrom source path not found

**Severity:** Error

**Description:** The source named by `opt.MapFrom(s => s.Nav.Prop)` or `[MapFrom("Nav.Prop")]` could not be resolved on the source type. OpenAutoMapper follows the configured path (including navigation properties, which projections keep as joins); it never falls back to a same-named member on the source, because that would silently map the wrong data.

**Fix:** Correct the member path (names are exact), or map the member another way.

```csharp
CreateProjection<Product, ProductDto>()
    .ForMember(d => d.Color, o => o.MapFrom(s => s.Category.Color)); // the category's color, not Product.Color
```

---

## Summary Table

| Code | Severity | Description |
|---|---|---|
| OM0001 | Error | Compiler too old for the source generators (SDK before 9.0.300) |
| OM1001 | Error | Source type unknown at compile time |
| OM1002 | Error | Destination type unknown at compile time |
| OM1003 | Error | Open generic mapping not supported |
| OM1004 | Error | Interface destination type not supported |
| OM1010 | Warning | Unmapped destination property |
| OM1011 | Warning | Sensitive property mapped without explicit configuration |
| OM1020 | Error | Invalid MaxDepth value |
| OM1021 | Error | Include type mismatch |
| OM1022 | Error | IncludeBase type mismatch |
| OM1030 | Info | Circular reference detected |
| OM1050 | Error | No matching constructor |
| OM1051 | Warning | ForCtorParam parameter not found |
| OM1060 | Error | MapFrom source path not found |

## SQL diagnostics (OMSQL)

Reported by the SQL generators (`OpenAutoMapper.Sql.SqlServer`, `OpenAutoMapper.Sql.Postgres`) on `[Sql]` methods; some codes come from one of them only. All are errors except OMSQL021 (a warning), and point at the `[Sql]` attribute. A method with an error still gets a body (it throws `InvalidOperationException`), so the build shows the OMSQL error rather than a missing-implementation error (CS8795). The exceptions are declarations no body can be written for: a generic method, or one in a type that isn't `partial`.

| Code | Meaning | Usual fix |
|---|---|---|
| OMSQL001 | The SQL doesn't parse (T-SQL, SQL Server 2022 syntax), or contains `GO` (a tool's batch separator, not T-SQL). | Fix the SQL; the message gives the line and column. Split batches into several methods. |
| OMSQL002 | Unsupported method shape: not `partial`, a containing type that isn't partial or is generic, no `ISqlSession`/`SqlServerSession` first or `CancellationToken` last, `ref`/`out` parameters, an unsupported return type, a `SqlSource<T>` method that takes `ISqlSession` or a `CancellationToken` or whose `T` isn't a class or record, SQL that returns no rows behind a method that expects rows, `Task<int>` (a row count) on SQL whose last statement isn't an INSERT, UPDATE, DELETE or MERGE (`PRINT`, `SET`, `COMMIT` and the end of a `TRY` block reset `@@ROWCOUNT`), or (SQL Server) a result column that matches two members only ignoring underscores (`item__id` with members `ItemId` and `Item_Id`). | Declare `static partial Task<...> M(ISqlSession session, ..., CancellationToken ct)` in a partial type; for a row count, end the SQL (each `IF`/`ELSE` branch) with the data modification; alias an ambiguous column to the member's exact name. |
| OMSQL003 | The SQL uses a parameter the method doesn't declare. | Add the method parameter (names match without `@`, case-insensitively). |
| OMSQL004 | A method parameter isn't used by the SQL. | Remove it or use it. |
| OMSQL005 | A parameter's SQL type can't be inferred (it isn't compared with or assigned to a column, e.g. inside a function call or a procedure argument). | Add `[SqlParam("varchar(20)")]` (or `IsTableType = true` with the table type name). |
| OMSQL006 | Unknown table, view, alias or column (not in the metadata). | Fix the name, or regenerate the metadata. |
| OMSQL007 | An unqualified column exists in more than one table of the query. | Qualify it with the table alias. |
| OMSQL008 | `SELECT *`. | List the columns. |
| OMSQL009 | A result expression has no name. | Add `AS Name`. |
| OMSQL010 | A result column has no member in the result type. | Add the member, or drop the column. |
| OMSQL011 | A member of the result type has no result column. For a `SqlSource<T>`, the members are `T`'s OData members (public readable properties, computed ones included, without `[ODataIgnore]` or `[JsonIgnore]`; navigations need none). | Select it, or mark the member `[SqlIgnore]` (for a `SqlSource<T>`, `[ODataIgnore]`). |
| OMSQL012 | A column (or parameter) type doesn't fit the member (or method parameter), or a nullable column maps to a non-nullable member. | Change the member type or the SQL (`CAST`, `ISNULL`). |
| OMSQL013 | A method returning one row (or a reference-type scalar) isn't nullable, but returns null when no row matches. | Declare `Task<T?>`. |
| OMSQL014 | The SQL returns more than one result set. | Split it into several methods. |
| OMSQL015 | Unsupported parameter type (e.g. a table-valued parameter of strings). | Use a supported type, or `IEnumerable<SqlDataRecord>`. |
| OMSQL016 | Unknown SQL Server type name in metadata or `[SqlParam]`. | Fix the type name. |
| OMSQL017 | A parameter meets columns of different types; or (1.4.0) a `WITH` column of `OPENJSON(@list)` has another type than the table column it is compared with or assigned to, so SQL Server would convert the table's column. | Choose one with `[SqlParam("...")]`; for OPENJSON, declare the type the message gives in the `WITH` clause: the column's own, or for a string column a longer string of its kind (`varchar(8000)`), since OPENJSON cuts a value to its `WITH` length. |
| OMSQL018 | The generator failed on this method (a generator bug). | Please report it with the SQL. |
| OMSQL019 | Two result columns have the same name, or two columns meet one member (`item_id` and `ItemId` both fill `ItemId`: columns match members ignoring case and underscores). | Give each a distinct alias, or drop one. |
| OMSQL020 | The SQL is a constant, a concatenation or an interpolation instead of a string literal. | Write the SQL as a literal on the attribute (raw `"""` and verbatim `@""` literals work). For SQL built at runtime, use `[SqlReader]`. |
| OMSQL021 | Warning (PostgreSQL): the query has no description, or its SQL or parameter types changed since it was described. A method that returns rows maps its result by name and checks it when it runs; a method returning `SqlSource<T>` throws `InvalidOperationException`, so its OData entity set answers 500. | Run `oam sql prepare` and build again (see [PostgreSQL](postgres.md)). |
| OMSQL022 | A method takes `ISqlSession` and the project has both the SQL Server and the PostgreSQL generator. | Take `SqlServerSession` or `PostgresSession`. |
| OMSQL023 | A method returning `SqlSource<T>` has SQL that isn't a single `SELECT` (several statements, a data modification, or a top-level `WITH` CTE / `WITH XMLNAMESPACES` on SQL Server, which cannot nest a CTE in a derived table). On SQL Server, also text the T-SQL parser leaves outside the query other than whitespace, comments and `;`: the base is cut where the parser ends the query, which is before a trailing `FOR SYSTEM_TIME` of a table without an alias (`FROM dbo.orders FOR SYSTEM_TIME ALL`), so the composed query would lose it. | Keep one `SELECT`; OData composes around it. On SQL Server, rewrite a top-level `WITH` as a derived table, view, or inline table-valued function. Give the table before a trailing `FOR SYSTEM_TIME` an alias (`FOR SYSTEM_TIME ALL AS o`), or move it into a derived table. |
| OMSQL024 | A method returning `SqlSource<T>` sorts, pages or redirects its rows at the top level of its SQL: `ORDER BY`, `TOP`, `OFFSET`/`FETCH`, `LIMIT`, `INTO`, `FOR` or `OPTION`. | Drop it (OData sorts and pages around the query), or move it into a subquery. |
| OMSQL025 | A member of a `SqlSource<T>` view model is `[SqlIgnore]` but not `[ODataIgnore]`: it is still an OData member, which needs a column. | Mark it `[ODataIgnore]` to leave it out of OData, or select a column for it and remove `[SqlIgnore]`. |
| OMSQL026 | Info, off by default: a navigation-shaped member of a result type binds to no column because its navigation handling is `Ignore` (`[assembly: SqlNavigations(SqlNavigationHandling.Ignore)]` or `[SqlResult(Navigations = SqlNavigationHandling.Ignore)]`; see [SQL](sql.md)). | Nothing to fix: it lists what the opt-in leaves out. Turn it on in a `.globalconfig` beside the project (`is_global = true`, `dotnet_diagnostic.OMSQL026.severity = suggestion`); an `.editorconfig` `[*.cs]` section doesn't reach the SQL generators' diagnostics. |
| OMSQL027 | A list parameter without a table type (1.4.0) is sent as JSON, and the SQL doesn't read it as such: SQL Server needs `OPENJSON(@p) WITH (…)` as its only use, one `'$'` column for a list of values, paths `'$.<Member>'` naming the row's members exactly (case-sensitive), every member read, `WITH` types that hold the values; PostgreSQL needs `jsonb_to_recordset(@p) AS r(<column> <type>, …)` as its only use, a member for each column and a column for each member. | Read it as shown in [SQL](sql.md#parameters) or [PostgreSQL](postgres.md); `[SqlIgnore]` leaves a row member out; for a table-valued parameter add `[SqlParam("<table type>", IsTableType = true)]`. |
| OMSQL028 | Warning (SQL Server, 1.4.0): a `SqlSource<T>` view model's string or `DateTime` member reads a column whose type the generator can't tell (a computed expression, a source it can't see through), so filters on it send `nvarchar(4000)` (`datetime2` for a `DateTime`), and SQL Server converts the column to compare; or a member's `[SqlStoreType]` differs from its column's known type, which is used. | Select a typed column (one from a table, through derived tables, or a `CAST`), or give the member `[SqlStoreType("<type>")]` (`[property: SqlStoreType(…)]` on a positional record's parameter); remove an attribute the column's type overrides. An unknown type in it is OMSQL016, one the member can't hold OMSQL012. |

Result columns meet members by name, ignoring case and underscores (`created_at` fills `CreatedAt`), on both providers;
a column with a member's exact name (ignoring case) wins. Until 1.3.0 the SQL Server generator ignored case only.

## OData diagnostics (OMODATA)

Reported by the OData generator (`OpenAutoMapper.OData`) on `[ODataEntity]` types. All are errors. A type with an
error in its members gets an implementation of `IODataEntity<T>` whose members throw, so a navigation to it or a
`MapEntitySet` over it still compiles and the OMODATA error is the build's only one; a type whose declaration is wrong
(OMODATA001, 002, 006) gets none. See [OData](odata.md).

| Code | Meaning | Fix |
|---|---|---|
| OMODATA001 | The type, or a type containing it, isn't `partial`. | Add `partial`. |
| OMODATA002 | The type is generic, or nested in a generic type. | Use a non-generic type. |
| OMODATA003 | No key: no `[Key]` member (System.ComponentModel.DataAnnotations) and no member named `Id`, or the key is nullable. | Mark a non-nullable member `[Key]`, or name it `Id`. |
| OMODATA004 | A member's type can't be exposed: not a supported scalar (`bool`, `byte`, `short`, `int`, `long`, `float`, `double`, `decimal`, `string`, `Guid`, `DateTime`, `DateTimeOffset`, `DateOnly`, `TimeOnly`, an enum over `byte`, `short`, `int` or `long`), an `[ODataEntity]`, or a list of one. There are no complex types. | Change the type, or mark the member `[ODataIgnore]`. |
| OMODATA005 | Two members have the same OData name (`[JsonPropertyName]`, the C# name, or since 1.4.0 the name a naming policy gives: `URL` and `Url` are both `url` under `ODataNamingPolicy.CamelCase`). | Rename one with `[JsonPropertyName]`, or mark it `[ODataIgnore]`. |
| OMODATA006 | The type is `static` or `abstract`. | Use a concrete type. |
| OMODATA008 | An OData name isn't an identifier: a letter or `_`, then letters, digits or `_`, at most 128 characters. | Change the `[JsonPropertyName]`. |
| OMODATA009 | A navigation has no usable foreign key. A single-valued navigation `X` joins the target's key with a member of this type (`XId`, or the one `[ForeignKey]` names); a collection joins this type's key with a member of the target (this type's name without a `Dto`, `ViewModel` or `Model` suffix plus `Id`, or the one `[ForeignKey]` names). The member is missing or not an OData member, the two aren't both integers, both strings or both Guids, or the key has several members. | Name the member with `[ForeignKey]` (`System.ComponentModel.DataAnnotations.Schema`) on the navigation, fix its type, or mark the navigation `[ODataIgnore]`. |
| OMODATA010 | Two types take the same OData name (an entity type's or an enum type's: its C# namespace and its own name), such as nested types of one name in one namespace. `$metadata` and navigations need one type per name. | Rename one, or move it to another namespace. |

OMODATA007 (no constructor a generated reader could call) was retired before 1.3.0: view models are never constructed,
so their constructors don't matter. The number isn't reused.

## Suppressing Diagnostics

If you need to suppress a diagnostic (not recommended in most cases), you can use the standard C# `#pragma` directive:

```csharp
#pragma warning disable OM1010
cfg.CreateMap<Source, Dest>();
#pragma warning restore OM1010
```

Or suppress in the project file:

```xml
<PropertyGroup>
  <NoWarn>$(NoWarn);OM1010</NoWarn>
</PropertyGroup>
```

## Next Steps

- [Configuration](configuration.md) — how to fix common mapping issues
- [AOT Guide](aot-guide.md) — understanding AOT-related constraints
- [Migration from AutoMapper](migration-from-automapper.md) — migration guide
