using System.Text;

namespace OpenAutoMapper.Cli.Scaffold;

internal sealed record WriterOptions(string Namespace, bool Records, bool NullableAnnotations, string DefaultSchema = "dbo", bool Postgres = false)
{
    /// <summary>The C# type of a column type, by the provider's type names.</summary>
    public string? ClrType(string storeType) => Postgres ? Names.PostgresClrType(storeType) : Names.ClrType(storeType);
}

/// <summary>Writes scaffolded C#: the table metadata file and row types. Pure functions of the catalog, so golden files test them.</summary>
internal static class CSharpWriter
{
    private const string Header = "// Scaffolded by oam sql scaffold. Edit freely; scaffolding again with --force overwrites this file.";

    /// <summary>
    /// The [assembly: SqlColumn] metadata the generator checks SQL against (ADR 0001 D3), with the types SQL Server
    /// describes. One metadata file per project: it carries the project-wide [SqlMetadata] marker.
    /// </summary>
    public static string Metadata(IEnumerable<CatalogTable> tables, string defaultSchema)
    {
        var text = new StringBuilder();
        text.Append(Header).Append('\n');
        text.Append("// Table metadata for build-time SQL checks. When the schema changes: oam sql scaffold --metadata-only --force\n");
        text.Append("using OpenAutoMapper.Sql;\n\n");
        text.Append("[assembly: SqlMetadata]\n");
        text.Append("[assembly: SqlDefaultSchema(").Append(Names.Literal(defaultSchema)).Append(")]\n");
        foreach (var table in tables)
        {
            text.Append('\n');
            text.Append("[assembly: SqlTable(").Append(Names.Literal(table.Schema)).Append(", ").Append(Names.Literal(table.Name)).Append(table.IsView ? ", IsView = true" : "").Append(")]\n");
            foreach (var column in table.Columns)
            {
                text.Append("[assembly: SqlColumn(")
                    .Append(Names.Literal(table.Schema)).Append(", ")
                    .Append(Names.Literal(table.Name)).Append(", ")
                    .Append(Names.Literal(column.Name)).Append(", ")
                    .Append(Names.Literal(column.IsRowVersion ? "rowversion" : column.StoreType));
                Flag(text, column.IsNullable, "IsNullable");
                Flag(text, column.IsKey, "IsKey");
                Flag(text, column.IsIdentity, "IsIdentity");
                Flag(text, column.IsRowVersion, "IsRowVersion");
                Flag(text, column.IsComputed, "IsComputed");
                text.Append(")]\n");
            }
        }

        return text.ToString();
    }

    /// <summary>
    /// A row type for a table, view or procedure result. Members are named after the columns; a procedure's result
    /// can't be aliased, so its members keep every column name that is already a C# identifier.
    /// </summary>
    public static string RowType(string typeName, string source, IReadOnlyList<CatalogColumn> columns, WriterOptions options, string? usage = null, bool procedure = false)
    {
        var members = Names.Members(typeName, columns.Select(c => c.Name), keepIdentifiers: procedure);
        var text = new StringBuilder();
        text.Append(Header).Append('\n');
        text.Append("namespace ").Append(options.Namespace).Append(";\n\n");
        var skipped = columns.Where(c => options.ClrType(c.StoreType) is null).ToList();
        if (options.Records)
        {
            Skipped(text, skipped, "");
        }

        text.Append("/// <summary>").Append(Xml(source)).Append(".</summary>\n");
        if (usage is not null)
        {
            text.Append("/// <remarks>").Append(Xml(usage)).Append("</remarks>\n");
        }

        var supported = new List<(CatalogColumn Column, string Member, string Type)>();
        foreach (var (column, member) in columns.Zip(members))
        {
            var clr = options.ClrType(column.StoreType);
            if (clr is not null)
            {
                supported.Add((column, member, Type(clr, column.IsNullable, options)));
            }
        }

        if (options.Records)
        {
            foreach (var (column, member, _) in supported.Where(s => NeedsAlias(s.Column, s.Member, options)))
            {
                text.Append("/// <param name=\"").Append(member.TrimStart('@')).Append("\">").Append(Xml(AliasNote(column, member, procedure))).Append("</param>\n");
            }

            text.Append("public sealed record ").Append(typeName).Append('(');
            text.Append(string.Join(", ", supported.Select(s => s.Type + " " + s.Member)));
            text.Append(");\n");
            return text.ToString();
        }

        text.Append("public sealed class ").Append(typeName).Append('\n').Append("{\n");
        var first = true;
        foreach (var (column, member, type) in supported)
        {
            if (!first)
            {
                text.Append('\n');
            }

            first = false;
            if (NeedsAlias(column, member, options))
            {
                text.Append("    /// <summary>").Append(Xml(AliasNote(column, member, procedure))).Append("</summary>\n");
            }

            text.Append("    public ").Append(type).Append(' ').Append(member).Append(" { get; set; }").Append(Initializer(type, options)).Append('\n');
        }

        if (skipped.Count > 0 && supported.Count > 0)
        {
            text.Append('\n');
        }

        Skipped(text, skipped, "    ");
        text.Append("}\n");
        return text.ToString();
    }

    /// <summary>A result type to fill in by hand, for a statement SQL Server can't describe.</summary>
    public static string Stub(string typeName, string source, string reason, WriterOptions options)
    {
        var text = new StringBuilder();
        text.Append(Header).Append('\n');
        text.Append("namespace ").Append(options.Namespace).Append(";\n\n");
        text.Append("/// <summary>").Append(Xml(source)).Append(".</summary>\n");
        text.Append("/// <remarks>\n");
        text.Append("/// SQL Server can't describe this result without running it (").Append(Xml(reason)).Append(").\n");
        text.Append("/// Add one property per result column, named like the column and typed like it; the schema check\n");
        text.Append("/// (OpenAutoMapper.Sql.Testing) verifies it on a fixture database. Or run\n");
        text.Append("/// oam sql proc-template --run-on-fixture against a database carrying the fixture marker.\n");
        text.Append("/// </remarks>\n");
        text.Append("public sealed class ").Append(typeName).Append('\n').Append("{\n");
        text.Append("    // TODO: one property per result column.\n");
        text.Append("}\n");
        return text.ToString();
    }

    // Results map to members by name, ignoring case: only a name that differs by more than case needs an alias.
    // PostgreSQL results also map snake_case columns to members ignoring underscores (item_id to ItemId).
    private static bool NeedsAlias(CatalogColumn column, string member, WriterOptions options) =>
        !string.Equals(member.TrimStart('@'), column.Name, StringComparison.OrdinalIgnoreCase)
        && !(options.Postgres && string.Equals(member.TrimStart('@'), column.Name.Replace("_", "", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase));

    private static string AliasNote(CatalogColumn column, string member, bool procedure) => procedure
        ? $"Column {Names.Quote(column.Name)} isn't a C# name, and a procedure's result can't be aliased: name the column {member.TrimStart('@')} in the procedure, or this member stays empty (results map to members by name)."
        : $"Column {Names.Quote(column.Name)}: select it AS {member.TrimStart('@')}, as results map to members by name.";

    private static void Skipped(StringBuilder text, List<CatalogColumn> skipped, string indent)
    {
        foreach (var column in skipped)
        {
            text.Append(indent).Append("// Column ").Append(SingleLine(Names.Quote(column.Name))).Append(" (").Append(SingleLine(column.StoreType)).Append(") has no supported C# type and was skipped.\n");
        }
    }

    private static string SingleLine(string text) =>
        string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Type(string clr, bool nullable, WriterOptions options)
    {
        if (!nullable)
        {
            return clr;
        }

        return Names.IsReferenceType(clr) ? (options.NullableAnnotations ? clr + "?" : clr) : clr + "?";
    }

    private static string Initializer(string type, WriterOptions options) =>
        !options.NullableAnnotations ? "" : type switch
        {
            "string" => " = \"\";",
            "byte[]" => " = global::System.Array.Empty<byte>();",
            _ when type.EndsWith("[]", StringComparison.Ordinal) => $" = global::System.Array.Empty<{type.Substring(0, type.Length - 2)}>();",
            _ => "",
        };

    private static void Flag(StringBuilder text, bool value, string name)
    {
        if (value)
        {
            text.Append(", ").Append(name).Append(" = true");
        }
    }

    // Text inside a /// comment: one line (SQL Server's messages quote the statement, line breaks included, and a line
    // without the /// prefix would be code), XML-escaped.
    private static string Xml(string text) =>
        string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);
}
