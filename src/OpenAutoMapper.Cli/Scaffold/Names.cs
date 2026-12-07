using System.Text;
using Microsoft.CodeAnalysis.CSharp;

namespace OpenAutoMapper.Cli.Scaffold;

/// <summary>SQL names to C# identifiers, and SQL Server types to C# types.</summary>
internal static class Names
{
    /// <summary>
    /// PascalCase from the parts between separators ("Display Name" → DisplayName, "Region.Code" → RegionCode,
    /// "is_active" → IsActive); the rest of each part keeps its case. A leading digit gets "_"; a keyword gets "@".
    /// </summary>
    public static string Identifier(string sqlName)
    {
        var text = new StringBuilder();
        var upper = true;
        foreach (var c in sqlName)
        {
            if (char.IsLetterOrDigit(c))
            {
                text.Append(upper ? char.ToUpperInvariant(c) : c);
                upper = false;
            }
            else
            {
                upper = true;
            }
        }

        if (text.Length == 0)
        {
            text.Append("Column");
        }

        if (char.IsDigit(text[0]))
        {
            text.Insert(0, '_');
        }

        var identifier = text.ToString();
        return SyntaxFacts.GetKeywordKind(identifier) != SyntaxKind.None ? "@" + identifier : identifier;
    }

    /// <summary>Member identifiers for columns: unique, and never the containing type's name (CS0542).</summary>
    /// <summary>
    /// Member names for columns, unique and never the type's name. With <paramref name="keepIdentifiers"/> a column whose
    /// name is already a C# identifier keeps it (a procedure's result can't be aliased, and results map by name).
    /// </summary>
    public static IReadOnlyList<string> Members(string typeName, IEnumerable<string> columns, bool keepIdentifiers = false)
    {
        var used = new HashSet<string>(StringComparer.Ordinal) { typeName.TrimStart('@') };
        var result = new List<string>();
        foreach (var column in columns)
        {
            var name = keepIdentifiers && SyntaxFacts.IsValidIdentifier(column)
                ? (SyntaxFacts.GetKeywordKind(column) != SyntaxKind.None ? "@" + column : column)
                : Identifier(column);
            var bare = name.TrimStart('@');
            var candidate = bare;
            for (var i = 1; used.Contains(candidate); i++)
            {
                candidate = bare + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            used.Add(candidate);
            result.Add(candidate == bare ? name : candidate);
        }

        return result;
    }

    /// <summary>
    /// The C# type for a SQL Server type, without nullability; null when unsupported (sql_variant, geography, ...).
    /// Non-keyword types are written global::System-qualified, so the file compiles without implicit usings and
    /// whatever its namespace or a table is called.
    /// </summary>
    public static string? ClrType(string storeType)
    {
        var name = BaseName(storeType);
        return name switch
        {
            "bit" => "bool",
            "tinyint" => "byte",
            "smallint" => "short",
            "int" => "int",
            "bigint" => "long",
            "decimal" or "numeric" or "money" or "smallmoney" => "decimal",
            "float" => "double",
            "real" => "float",
            "char" or "varchar" or "nchar" or "nvarchar" or "text" or "ntext" or "xml" => "string",
            "date" => "global::System.DateOnly",
            "datetime" or "datetime2" or "smalldatetime" => "global::System.DateTime",
            "datetimeoffset" => "global::System.DateTimeOffset",
            "time" => "global::System.TimeOnly",
            "uniqueidentifier" => "global::System.Guid",
            "binary" or "varbinary" or "image" or "rowversion" or "timestamp" => "byte[]",
            _ => null,
        };
    }

    /// <summary>
    /// The C# type for a PostgreSQL type (format_type's names: "integer", "character varying(20)", "timestamp with time
    /// zone", "text[]"), without nullability; null when unsupported (enums, composites, ranges, geometry, ...).
    /// </summary>
    public static string? PostgresClrType(string storeType)
    {
        var name = storeType.Trim().ToLowerInvariant();
        var open = name.IndexOf('(', StringComparison.Ordinal);
        if (open >= 0)
        {
            var close = name.IndexOf(')', open);
            name = string.Concat(name.AsSpan(0, open), close < 0 ? default : name.AsSpan(close + 1)).Trim();
        }

        if (name.EndsWith("[]", StringComparison.Ordinal))
        {
            var element = PostgresClrType(name.Substring(0, name.Length - 2));
            return element is null || element.EndsWith("[]", StringComparison.Ordinal) ? null : element + "[]";
        }

        return name switch
        {
            "boolean" => "bool",
            "smallint" => "short",
            "integer" => "int",
            "bigint" => "long",
            "numeric" => "decimal",
            "real" => "float",
            "double precision" => "double",
            "text" or "character varying" or "character" or "\"char\"" or "name" or "citext" or "json" or "jsonb" or "xml" => "string",
            "uuid" => "global::System.Guid",
            "bytea" => "byte[]",
            "date" => "global::System.DateOnly",
            "time without time zone" => "global::System.TimeOnly",
            "timestamp without time zone" => "global::System.DateTime",
            "timestamp with time zone" => "global::System.DateTimeOffset",
            "interval" => "global::System.TimeSpan",
            "xid" or "oid" => "uint",
            "xid8" => "ulong",
            _ => null,
        };
    }

    public static bool IsReferenceType(string clrType) => clrType is "string" or "byte[]" || clrType.EndsWith("[]", StringComparison.Ordinal);

    public static string BaseName(string storeType)
    {
        var text = storeType.Trim().ToLowerInvariant();
        var open = text.IndexOf('(', StringComparison.Ordinal);
        return open < 0 ? text : text.Substring(0, open).Trim();
    }

    /// <summary>[name], with ] doubled.</summary>
    public static string Quote(string name) => "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";

    /// <summary>A C# string literal.</summary>
    public static string Literal(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    /// <summary>Whether <paramref name="name"/> matches a pattern with * and ? wildcards (case-insensitive).</summary>
    public static bool Matches(string pattern, string name)
    {
        var regex = "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace("\\*", ".*", StringComparison.Ordinal).Replace("\\?", ".", StringComparison.Ordinal) + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(name, regex, System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    }
}
