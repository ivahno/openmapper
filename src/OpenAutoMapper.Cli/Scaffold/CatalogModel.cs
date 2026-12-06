namespace OpenAutoMapper.Cli.Scaffold;

/// <summary>A column as scaffolding sees it: the type and nullability SQL Server describes, flags from the catalog.</summary>
internal sealed record CatalogColumn(
    string Name,
    string StoreType,
    bool IsNullable,
    bool IsKey = false,
    bool IsIdentity = false,
    bool IsRowVersion = false,
    bool IsComputed = false);

/// <summary>A table or view.</summary>
internal sealed record CatalogTable(string Schema, string Name, bool IsView, IReadOnlyList<CatalogColumn> Columns)
{
    public string FullName => Schema + "." + Name;
}

/// <summary>A procedure parameter with its declaration type ("int", "varchar(20)", "dbo.IntList" for a table type).</summary>
internal sealed record CatalogParameter(string Name, string StoreType, bool IsTable);

/// <summary>A procedure and its first result set (null when SQL Server can't describe it without running it).</summary>
internal sealed record CatalogProcedure(string Schema, string Name, IReadOnlyList<CatalogParameter> Parameters, IReadOnlyList<CatalogColumn>? Result, string? NotDescribableReason)
{
    public string FullName => Schema + "." + Name;

    /// <summary>"EXEC [schema].[name] @a, @b;"</summary>
    public string ExecSql => $"EXEC {Names.Quote(Schema)}.{Names.Quote(Name)}{(Parameters.Count == 0 ? "" : " " + string.Join(", ", Parameters.Select(p => p.Name)))};";
}
