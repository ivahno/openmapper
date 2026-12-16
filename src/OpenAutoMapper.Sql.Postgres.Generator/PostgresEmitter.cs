using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using OpenAutoMapper.Sql.Generators;
using static OpenAutoMapper.Sql.Generators.EmitText;

namespace OpenAutoMapper.Sql.Postgres.Generator;

internal static class PostgresEmitter
{
    private const string Shape = "global::OpenAutoMapper.Sql.SqlShape";
    private const string DbType = "global::NpgsqlTypes.NpgsqlDbType";

    public static void Emit(SourceProductionContext context, MethodModel method, bool ambiguous, EquatableArray<DescriptionModel> descriptions)
    {
        foreach (var error in method.ShapeErrors.Items)
        {
            context.ReportDiagnostic(Diagnostic.Create(SqlDiagnostics.ById(error.Id), error.Location.ToLocation(), error.Arguments.Items.Cast<object>().ToArray()));
        }

        if (ambiguous)
        {
            context.ReportDiagnostic(Diagnostic.Create(SqlDiagnostics.AmbiguousProvider, method.Location.ToLocation(), method.QueryName));
        }

        if (method.ShapeErrors.Count > 0 || ambiguous)
        {
            // ADR 0001 D5: always a body, so the build shows the OMSQL error and not CS8795 as well. It throws.
            if (method.CanStub)
            {
                context.AddSource(method.HintName, Stub(method));
            }

            return;
        }

        var diagnostics = new List<Diagnostic>();
        void Report(DiagnosticDescriptor descriptor, params string[] args) =>
            diagnostics.Add(Diagnostic.Create(descriptor, method.Location.ToLocation(), args.Cast<object>().ToArray()));

        string source;
        try
        {
            source = EmitBody(method, descriptions, Report, () => diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A generator bug must not take down every other method: report it, keep this one compiling.
            diagnostics.Clear();
            Report(SqlDiagnostics.GeneratorFailure, method.QueryName, exception.GetType().Name + ": " + exception.Message);
            source = Stub(method);
        }

        foreach (var diagnostic in diagnostics)
        {
            context.ReportDiagnostic(diagnostic);
        }

        context.AddSource(method.HintName, source);
    }

    private static string EmitBody(MethodModel method, EquatableArray<DescriptionModel> descriptions, Action<DiagnosticDescriptor, string[]> report, Func<bool> hasErrors)
    {
        if (method.IsReader)
        {
            var readerColumns = new List<string>();
            var readerMode = method.ReturnKind;
            var reader = BuildReader(method, null, null, report, readerColumns, new List<RegistryColumn>(), ref readerMode);
            return hasErrors() ? Stub(method) : Render(method, method.Sql, method.Sql, new List<string>(), new List<RegistryParameter>(), readerColumns, new List<RegistryColumn>(), reader, readerMode, "", byName: true);
        }

        if (!method.SqlIsLiteral)
        {
            report(SqlDiagnostics.NonLiteralSql, new[] { method.QueryName });
        }

        var scan = PgSqlText.Scan(method.Sql);
        foreach (var ambiguity in scan.Ambiguities)
        {
            // Npgsql decides which placeholders it binds and PostgreSQL what runs: they must read the SQL alike.
            report(SqlDiagnostics.ParseError, new[] { method.QueryName, "Npgsql and PostgreSQL read it differently " + ambiguity + "; add a space or rewrite that part" });
        }

        var statements = scan.Statements;
        if (statements.Count == 0)
        {
            report(SqlDiagnostics.InvalidMethod, new[] { method.QueryName, "its SQL is empty" });
            return Stub(method);
        }

        if (statements.Any(s => s.HasPositionalPlaceholder))
        {
            // A single statement is rewritten to $1..$n at build time; a raw $1 in the SQL would alias the first parameter.
            report(SqlDiagnostics.ParseError, new[] { method.QueryName, "positional placeholders ($1, $2) are not supported; use named @name placeholders matching the method's parameters" });
        }

        var parameterCode = new List<string>();
        var registryParameters = new List<RegistryParameter>();
        var commandSql = BindParameters(method, statements, report, parameterCode, registryParameters, out var creators);

        var key = DescriptionKey(method.Sql, registryParameters.Select(p => p.Name + ":" + p.Type));
        var described = descriptions.Items.FirstOrDefault(d => d.Key == key);
        if (method.ReturnKind == ReturnKind.Source)
        {
            return EmitSource(method, statements, creators, registryParameters, described, descriptions.Count == 0, key, report, hasErrors);
        }

        bool? returnsRows;
        if (described is not null)
        {
            returnsRows = described.Columns.Count > 0;
        }
        else
        {
            var rowStatements = statements.Count(s => s.ReturnsRows == true);
            if (rowStatements > 1)
            {
                report(SqlDiagnostics.MultipleResultSets, new[] { method.QueryName });
            }

            returnsRows = rowStatements > 0 ? true : statements[statements.Count - 1].ReturnsRows;
        }

        var columns = new List<string>();
        var registryColumns = new List<RegistryColumn>();
        string? readerCode = null;
        var mode = method.ReturnKind;
        if (mode is not ReturnKind.Execute and not ReturnKind.None)
        {
            readerCode = BuildReader(method, described, returnsRows, report, columns, registryColumns, ref mode);
        }

        if (method.NullableResultRequired)
        {
            report(SqlDiagnostics.NullableResultRequired, new[] { method.QueryName, (method.ElementType ?? "T").TrimEnd('?') });
        }

        if (hasErrors())
        {
            return Stub(method);
        }

        if (described is null)
        {
            report(SqlDiagnostics.NotDescribed, new[] { method.QueryName, descriptions.Count == 0 ? "has no description" : "changed since it was described", "its result is mapped by name and checked when it runs" });
        }

        return Render(method, method.Sql, commandSql, parameterCode, registryParameters, columns, registryColumns, readerCode, mode, key, byName: described is null);
    }

    /// <summary>
    /// The parameters' code and registry entries; returns the SQL the command sends. A single statement is sent with
    /// positional placeholders ($1, unnamed parameters), rewritten here once instead of by Npgsql on every execution;
    /// several statements keep their names (Npgsql splits them).
    /// </summary>
    private static string BindParameters(MethodModel method, List<PgSqlText.Statement> statements, Action<DiagnosticDescriptor, string[]> report, List<string> code, List<RegistryParameter> registry, out Dictionary<string, string> creators)
    {
        // Npgsql matches a placeholder to a parameter ignoring case: two parameters that differ only by case can't both be.
        var clash = method.Parameters.Items.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (clash is not null)
        {
            report(SqlDiagnostics.InvalidMethod, new[] { method.QueryName, $"parameters {string.Join(" and ", clash.Select(p => p.Name))} differ only by case, and placeholders match parameters ignoring case: rename one" });
        }

        // As Npgsql: @name and :name are placeholders when a parameter of that name (any case) exists; an @name
        // without one stays in the SQL, where PostgreSQL reads '@' as an operator, so it's reported (a misspelling).
        var declared = new HashSet<string>(method.Parameters.Items.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var placeholder in statements.SelectMany(s => s.Placeholders))
        {
            if (declared.Contains(placeholder.Name))
            {
                used.Add(placeholder.Name);
            }
            else if (placeholder.Prefix == '@' && !used.Contains(placeholder.Name))
            {
                report(SqlDiagnostics.SqlParameterNotDeclared, new[] { method.QueryName, "@" + placeholder.Name });
                used.Add(placeholder.Name);
            }
        }

        var created = new Dictionary<string, (string Type, string Settings, string Value)>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in method.Parameters.Items)
        {
            if (!used.Contains(parameter.Name))
            {
                report(SqlDiagnostics.MethodParameterUnused, new[] { method.QueryName, parameter.Name });
                continue;
            }

            if (parameter.Json is { IsRows: true } rows && !parameter.IsTableType)
            {
                // 1.4.0 S5: a list of rows, sent as jsonb for jsonb_to_recordset(@p) AS r(<column> <type>, …).
                if (JsonbParameter(method, statements, parameter, rows, report) is { } jsonb)
                {
                    created[parameter.Name] = ("string", $"NpgsqlDbType = {DbType}.Jsonb, ", jsonb);
                    registry.Add(new RegistryParameter(parameter.Name, "jsonb", false, true));
                }

                continue;
            }

            var value = Identifier(parameter.Name);
            var nullable = parameter.IsNullable;
            string clrType;
            string? dbType;
            string pgName;
            switch (parameter.Kind)
            {
                case ClrKind.Unsupported:
                    report(SqlDiagnostics.UnsupportedParameterType, new[] { method.QueryName, parameter.Name, parameter.TypeName });
                    continue;

                case ClrKind.Enum:
                    {
                        // Sent as its underlying integer (byte as smallint, which PostgreSQL has instead of a one-byte integer).
                        var storage = parameter.EnumUnderlying == "byte" ? "short" : parameter.EnumUnderlying ?? "int";
                        clrType = storage + (nullable ? "?" : "");
                        dbType = storage switch { "short" => "Smallint", "long" => "Bigint", _ => "Integer" };
                        pgName = storage switch { "short" => "smallint", "long" => "bigint", _ => "integer" };
                        value = nullable ? $"({storage}?){value}" : $"({storage}){value}";
                        break;
                    }

                case ClrKind.Byte:
                    clrType = nullable ? "short?" : "short";
                    dbType = "Smallint";
                    pgName = "smallint";
                    value = nullable ? $"(short?){value}" : $"(short){value}";
                    break;

                case ClrKind.Array:
                    {
                        // PostgresRules only makes arrays of element kinds PgTypes knows.
                        var element = PgTypes.Scalar(parameter.ElementKind);
                        var elementName = PgTypes.ScalarName(parameter.ElementKind)!;

                        // Npgsql writes arrays and IList<T>; another sequence (IReadOnlyList<T>, IEnumerable<T>) is passed as the
                        // IList<T> it usually is, and copied to an array only when it isn't one.
                        var isArrayOrList = parameter.TypeName.EndsWith("[]", StringComparison.Ordinal) || parameter.TypeName.StartsWith("global::System.Collections.Generic.List<", StringComparison.Ordinal);
                        if (isArrayOrList)
                        {
                            clrType = parameter.TypeName + (nullable && method.NullableEnabled ? "?" : "");
                        }
                        else
                        {
                            var elementType = ElementTypeName(parameter.TypeName);
                            var list = $"global::System.Collections.Generic.IList<{elementType}>";
                            clrType = list + (nullable && method.NullableEnabled ? "?" : "");
                            var copy = $"{value} as {list} ?? global::System.Linq.Enumerable.ToArray({value})";
                            value = nullable ? $"{value} is null ? null : {copy}" : copy;
                        }

                        dbType = element is { } e ? $"Array | {DbType}.{e.DbType}" : null;
                        pgName = elementName.Length == 0 ? "" : elementName + "[]";
                        break;
                    }

                default:
                    {
                        var scalar = PgTypes.Scalar(parameter.Kind);
                        var isValueType = parameter.Kind is not (ClrKind.String or ClrKind.Bytes);
                        clrType = parameter.TypeName + (nullable && (isValueType || method.NullableEnabled) ? "?" : "");
                        dbType = scalar?.DbType;
                        pgName = scalar?.Name ?? "";
                        if (parameter.Kind == ClrKind.DateTimeOffset)
                        {
                            // timestamptz stores an instant; Npgsql refuses a non-zero offset, the instant is the same in UTC.
                            value = nullable ? $"{value}?.ToUniversalTime()" : $"{value}.ToUniversalTime()";
                        }

                        break;
                    }
            }

            var explicitType = parameter.SqlParamStoreType;
            var settings = new StringBuilder();
            if (explicitType is not null)
            {
                settings.Append("DataTypeName = ").Append(Literal(explicitType)).Append(", ");
                pgName = explicitType;
            }
            else if (dbType is not null)
            {
                settings.Append("NpgsqlDbType = ").Append(DbType).Append('.').Append(dbType).Append(", ");
            }

            created[parameter.Name] = (clrType, settings.ToString(), value);
            registry.Add(new RegistryParameter(parameter.Name, pgName, false, explicitType is not null));
        }

        static string Create(string clrType, string settings, string value) =>
            $"new global::Npgsql.NpgsqlParameter<{clrType}> {{ {settings}TypedValue = {value} }}";

        // Unnamed, as a single statement sends them: what a SqlSource's base parameters are made of (the dialect numbers them).
        creators = created.ToDictionary(p => p.Key, p => Create(p.Value.Type, p.Value.Settings, p.Value.Value), StringComparer.OrdinalIgnoreCase);
        if (statements.Count == 1)
        {
            var (positional, order) = PgSqlText.ToPositional(method.Sql, statements[0], created.Keys);
            foreach (var name in order)
            {
                code.Add($"__command.Parameters.Add({creators[name]});");
            }

            return positional;
        }

        foreach (var parameter in method.Parameters.Items.Where(p => created.ContainsKey(p.Name)))
        {
            var (clrType, settings, value) = created[parameter.Name];
            code.Add($"__command.Parameters.Add({Create(clrType, "ParameterName = " + Literal(parameter.Name) + ", " + settings, value)});");
        }

        return method.Sql;
    }

    /// <summary>
    /// A list of rows (1.4.0 S5): every placeholder of it must be the argument of <c>jsonb_to_recordset</c> (or
    /// <c>json_to_recordset</c>) with a column definition list, whose columns meet the row's members by name, ignoring
    /// case and underscores. The JSON keys are the columns' names as PostgreSQL folds them, since jsonb_to_recordset
    /// matches keys exactly (a key it doesn't find reads NULL). Returns the parameter's value, or null after reporting.
    /// </summary>
    private static string? JsonbParameter(MethodModel method, List<PgSqlText.Statement> statements, ParameterModel parameter, JsonListModel json, Action<DiagnosticDescriptor, string[]> report)
    {
        void Fail(string reason) => report(SqlDiagnostics.CollectionNotReadAsJson, new[] { method.QueryName, parameter.Name, reason });
        if (json.Problem is { } problem)
        {
            report(SqlDiagnostics.UnsupportedParameterType, new[] { method.QueryName, parameter.Name, problem });
            return null;
        }

        if (parameter.SqlParamStoreType is not null)
        {
            Fail("has [SqlParam(…)], which doesn't apply to a list of rows sent as jsonb; remove it");
            return null;
        }

        var row = json.ElementTypeName.Replace("global::", "");
        var keys = new Dictionary<string, (string Key, bool Utc)>(StringComparer.Ordinal);
        var comments = Comments(method.Sql);
        var ok = true;
        foreach (var placeholder in statements.SelectMany(s => s.Placeholders).Where(p => string.Equals(p.Name, parameter.Name, StringComparison.OrdinalIgnoreCase)))
        {
            var columns = RecordsetColumns(method.Sql, placeholder.Start, placeholder.Name.Length + 1, comments);
            if (columns is null)
            {
                Fail($"is sent as jsonb, so the SQL must read it with jsonb_to_recordset({placeholder.Prefix}{placeholder.Name}) AS r(<column> <type>, …) and use it nowhere else (json_to_recordset reads json)");
                return null;
            }

            foreach (var (name, type) in columns)
            {
                var member = json.Members.FirstOrDefault(m => m.ColumnName is { } cn && string.Equals(cn, name, StringComparison.OrdinalIgnoreCase))
                    ?? json.Members.FirstOrDefault(m => m.ColumnName is null && SqlColumnNames.Match(m.Name, name));
                if (member is null)
                {
                    Fail($"is a list of {row}, which has no member for column '{name}' of jsonb_to_recordset");
                    ok = false;
                    continue;
                }

                var utc = type.StartsWith("timestamptz", StringComparison.OrdinalIgnoreCase) || type.IndexOf("with time zone", StringComparison.OrdinalIgnoreCase) >= 0;
                if (keys.TryGetValue(member.Name, out var other) && other.Utc != utc && member.Kind == ClrKind.DateTime)
                {
                    Fail($"has member '{row}.{member.Name}' read as timestamptz and as timestamp; jsonb holds one value for it, an instant or a wall-clock time");
                    ok = false;
                    continue;
                }

                if (keys.TryGetValue(member.Name, out var known) && known.Key != name)
                {
                    Fail($"has member '{row}.{member.Name}' read under two names ('{known.Key}' and '{name}'); jsonb holds one key for it");
                    ok = false;
                    continue;
                }

                keys[member.Name] = (name, utc);
            }
        }

        foreach (var member in json.Members.Where(m => !keys.ContainsKey(m.Name)))
        {
            Fail($"has member '{row}.{member.Name}' that no jsonb_to_recordset column reads; read it or mark it [SqlIgnore]");
            ok = false;
        }

        if (!ok)
        {
            return null;
        }

        var writer = JsonItemWriter(json, parameter.Name, m => keys[m.Name].Key, _ => false, m => keys[m.Name].Utc);
        return $"global::OpenAutoMapper.Sql.SqlJson.Array({Identifier(parameter.Name)}{(parameter.IsNullable ? "!" : "")}, {writer}, \"{parameter.Name}\")";
    }

    /// <summary>
    /// The column definition list of <c>jsonb_to_recordset(&lt;placeholder&gt;) [AS] alias(name type, …)</c> around the
    /// placeholder at <paramref name="start"/>: names as PostgreSQL folds them (unquoted ones in lower case), types as
    /// written; null when the placeholder isn't such an argument.
    /// </summary>
    private static readonly char[] _whitespace = [' ', '\t', '\r', '\n'];

    internal static List<(string Name, string Type)>? RecordsetColumns(string sql, int start, int length) =>
        RecordsetColumns(sql, start, length, Comments(sql));

    private static List<(string Name, string Type)>? RecordsetColumns(string sql, int start, int length, bool[] comments)
    {
        // Before the placeholder: "jsonb_to_recordset(" (json_to_recordset takes json; the list is sent as jsonb).
        var i = SkipBack(sql, start - 1, comments);
        if (i < 0 || sql[i] != '(')
        {
            return null;
        }

        i = SkipBack(sql, i - 1, comments);
        var end = i + 1;
        while (i >= 0 && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_'))
        {
            i--;
        }

        if (!sql.Substring(i + 1, end - i - 1).Equals("jsonb_to_recordset", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // After it: an optional ::jsonb, ')', an optional AS, an optional alias, then the definition list.
        var j = Skip(sql, start + length, comments);
        if (j + 1 < sql.Length && sql[j] == ':' && sql[j + 1] == ':')
        {
            j = Skip(sql, j + 2, comments);
            var typeStart = j;
            while (j < sql.Length && (char.IsLetterOrDigit(sql[j]) || sql[j] == '_'))
            {
                j++;
            }

            if (!sql.Substring(typeStart, j - typeStart).Equals("jsonb", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            j = Skip(sql, j, comments);
        }

        if (j >= sql.Length || sql[j] != ')')
        {
            return null;
        }

        j = Skip(sql, j + 1, comments);
        if (Word(sql, j) is { } word && word.Equals("as", StringComparison.OrdinalIgnoreCase))
        {
            j = Skip(sql, j + 2, comments);
        }

        if (j < sql.Length && sql[j] == '"')
        {
            j = QuotedEnd(sql, j);
            if (j < 0)
            {
                return null;
            }

            j = Skip(sql, j, comments);
        }
        else if (Word(sql, j) is { } alias)
        {
            j = Skip(sql, j + alias.Length, comments);
        }

        if (j >= sql.Length || sql[j] != '(')
        {
            return null;
        }

        // The definitions, split at the commas outside parentheses, quotes and comments.
        var items = new List<string>();
        var item = new StringBuilder();
        var depth = 0;
        for (j++; j < sql.Length; j++)
        {
            var c = sql[j];
            if (comments[j])
            {
                j = Skip(sql, j, comments) - 1;
                item.Append(' ');
            }
            else if (c == '"')
            {
                var close = QuotedEnd(sql, j);
                if (close < 0)
                {
                    return null;
                }

                item.Append(sql, j, close - j);
                j = close - 1;
            }
            else if (c == '(')
            {
                depth++;
                item.Append(c);
            }
            else if (c == ')' && depth > 0)
            {
                depth--;
                item.Append(c);
            }
            else if (c == ')' || c == ',' && depth == 0)
            {
                items.Add(item.ToString().Trim());
                item.Clear();
                if (c == ')')
                {
                    break;
                }
            }
            else
            {
                item.Append(c);
            }
        }

        if (j >= sql.Length)
        {
            return null;
        }

        var columns = new List<(string, string)>();
        foreach (var definition in items)
        {
            string name;
            string type;
            if (definition.StartsWith("\"", StringComparison.Ordinal))
            {
                var close = QuotedEnd(definition, 0);
                if (close < 0)
                {
                    return null;
                }

                name = definition.Substring(1, close - 2).Replace("\"\"", "\"");
                type = definition.Substring(close).Trim();
            }
            else
            {
                var space = definition.IndexOfAny(_whitespace);
                if (space < 0)
                {
                    return null;
                }

                // PostgreSQL folds an unquoted name to lower case, ASCII letters only.
                name = new string(definition.Substring(0, space).Select(ch => ch is >= 'A' and <= 'Z' ? (char)(ch + 32) : ch).ToArray());
                type = definition.Substring(space + 1).Trim();
            }

            if (name.Length == 0 || type.Length == 0)
            {
                return null;
            }

            columns.Add((name, type));
        }

        return columns.Count == 0 ? null : columns;
    }

    /// <summary>The index after whitespace and comments from <paramref name="i"/>.</summary>
    private static int Skip(string sql, int i, bool[] comments)
    {
        while (i < sql.Length && (char.IsWhiteSpace(sql[i]) || comments[i]))
        {
            i++;
        }

        return i;
    }

    /// <summary>The index before whitespace and comments ending at <paramref name="i"/>.</summary>
    private static int SkipBack(string sql, int i, bool[] comments)
    {
        while (i >= 0 && (char.IsWhiteSpace(sql[i]) || comments[i]))
        {
            i--;
        }

        return i;
    }

    /// <summary>
    /// Which characters of <paramref name="sql"/> are in comments (<c>--</c> to the line's end, <c>/* */</c> nested), from
    /// one forward scan that also steps over string literals (<c>'…'</c>, <c>E'…'</c> with backslash escapes),
    /// quoted identifiers (<c>"…"</c>) and dollar quotes (<c>$tag$…$tag$</c>), so a <c>--</c> inside them isn't one.
    /// </summary>
    internal static bool[] Comments(string sql)
    {
        var comment = new bool[sql.Length];
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            var next = i + 1 < sql.Length ? sql[i + 1] : '\0';
            if (c == '-' && next == '-')
            {
                while (i < sql.Length && sql[i] != '\n')
                {
                    comment[i++] = true;
                }
            }
            else if (c == '/' && next == '*')
            {
                var depth = 0;
                do
                {
                    if (i + 1 < sql.Length && sql[i] == '/' && sql[i + 1] == '*')
                    {
                        depth++;
                        comment[i++] = true;
                    }
                    else if (i + 1 < sql.Length && sql[i] == '*' && sql[i + 1] == '/')
                    {
                        depth--;
                        comment[i++] = true;
                    }

                    comment[i++] = true;
                }
                while (i < sql.Length && depth > 0);
            }
            else if (c == '\'' || c == '"')
            {
                var escapes = c == '\'' && i > 0 && (sql[i - 1] == 'E' || sql[i - 1] == 'e') && (i < 2 || !char.IsLetterOrDigit(sql[i - 2]) && sql[i - 2] != '_');
                for (i++; i < sql.Length; i++)
                {
                    if (escapes && sql[i] == '\\')
                    {
                        i++;
                    }
                    else if (sql[i] == c)
                    {
                        if (i + 1 < sql.Length && sql[i + 1] == c)
                        {
                            i++;
                        }
                        else
                        {
                            break;
                        }
                    }
                }

                i++;
            }
            else if (c == '$' && DollarTag(sql, i) is { } tag)
            {
                var end = sql.IndexOf(tag, i + tag.Length, StringComparison.Ordinal);
                i = end < 0 ? sql.Length : end + tag.Length;
            }
            else
            {
                i++;
            }
        }

        return comment;
    }

    /// <summary>The dollar-quote tag (<c>$$</c>, <c>$tag$</c>) at <paramref name="i"/>, or null (a placeholder <c>$1</c> isn't one).</summary>
    private static string? DollarTag(string sql, int i)
    {
        // After an identifier character (as PgSqlText counts them: letters, digits, '_', '$', U+0080 and up) a '$' is
        // part of the name, not a dollar quote.
        if (i > 0 && (char.IsLetterOrDigit(sql[i - 1]) || sql[i - 1] is '_' or '$' || sql[i - 1] >= '\u0080'))
        {
            return null;
        }

        var j = i + 1;
        while (j < sql.Length && (char.IsLetter(sql[j]) || sql[j] == '_' || j > i + 1 && char.IsDigit(sql[j])))
        {
            j++;
        }

        return j < sql.Length && sql[j] == '$' ? sql.Substring(i, j - i + 1) : null;
    }

    /// <summary>The bare identifier at <paramref name="i"/>, or null.</summary>
    private static string? Word(string sql, int i)
    {
        var from = i;
        while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_'))
        {
            i++;
        }

        return i > from && !char.IsDigit(sql[from]) ? sql.Substring(from, i - from) : null;
    }

    /// <summary>The index after the quoted identifier starting at <paramref name="i"/> ("" escapes a quote), or -1.</summary>
    private static int QuotedEnd(string text, int i)
    {
        for (i++; i < text.Length; i++)
        {
            if (text[i] == '"')
            {
                if (i + 1 < text.Length && text[i + 1] == '"')
                {
                    i++;
                    continue;
                }

                return i + 1;
            }
        }

        return -1;
    }

    /// <summary>
    /// A method returning SqlSource&lt;T&gt; (ADR 0004 D3). The base rules come from the SQL text (one SELECT; nothing at its
    /// top level that sorts, pages or redirects the rows; no '*'), the columns from the description, as for any row result,
    /// and the SQL is cut at its placeholders. Without a current description the build warns (OMSQL021), as for any query,
    /// and the method throws: the names of the columns OData composes over are known only once PostgreSQL described them.
    /// </summary>
    private static string EmitSource(MethodModel method, List<PgSqlText.Statement> statements, Dictionary<string, string> creators, List<RegistryParameter> registryParameters, DescriptionModel? described, bool noDescriptions, string key, Action<DiagnosticDescriptor, string[]> report, Func<bool> hasErrors)
    {
        var statement = statements[0];
        var words = statement.TopLevelWords;
        var main = words.Count > 0 && words[0] == "with"
            ? words.FirstOrDefault(w => w is "select" or "values" or "table" or "insert" or "update" or "delete" or "merge")
            : words.FirstOrDefault();
        if (statements.Count > 1 || main != "select")
        {
            report(SqlDiagnostics.BaseNotSingleSelect, new[] { method.QueryName, statements.Count > 1 ? $"it has {statements.Count} statements" : "its statement is not a SELECT" });
            return Stub(method);
        }

        var clauses = new List<string>();
        for (var i = 0; i < words.Count; i++)
        {
            // "AS limit" names a column, and so does "o.limit".
            var clause = i > 0 && words[i - 1] == "as" || statement.TopLevelWordQualified[i] ? null : words[i] switch
            {
                "order" when i + 1 < words.Count && words[i + 1] == "by" => "ORDER BY",
                "for" when i + 1 < words.Count && words[i + 1] is "update" or "share" or "no" or "key" => "FOR",
                "limit" or "offset" or "fetch" or "into" => words[i].ToUpperInvariant(),
                _ => null,
            };
            if (clause is not null && !clauses.Contains(clause))
            {
                clauses.Add(clause);
            }
        }

        if (clauses.Count > 0)
        {
            report(SqlDiagnostics.BaseTopLevelClause, new[] { method.QueryName, string.Join(", ", clauses) });
        }

        if (statement.HasTopLevelStar)
        {
            report(SqlDiagnostics.SelectStar, new[] { method.QueryName });
        }

        var registryColumns = new List<RegistryColumn>();
        var sourceColumns = new List<SourceColumn>();
        var mode = ReturnKind.Source;
        BuildReader(method, described, true, report, new List<string>(), registryColumns, ref mode, sourceColumns);
        if (hasErrors())
        {
            return Stub(method);
        }

        if (described is null)
        {
            report(SqlDiagnostics.NotDescribed, new[] { method.QueryName, noDescriptions ? "has no description" : "changed since it was described", "the method throws InvalidOperationException and its entity set answers 500 until it is described" });
            return RenderSource(method, Provider(key), method.Sql, registryParameters, registryColumns, Dialect, null, sourceColumns, Array.Empty<(string, string)>(),
                $"The SQL of {method.QueryName} has no current description (OMSQL021), so the columns OData composes over are not known; run 'oam sql prepare' and build again.");
        }

        // Placeholders match parameters ignoring case, as Npgsql matches them; a slot carries the method parameter's name.
        string Canonical(string name) => method.Parameters.Items.First(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).Name;
        var order = new List<string>();
        var template = Cut(method.Sql, statement.Start, statement.End, statement.Placeholders.Where(p => creators.ContainsKey(p.Name)).Select(p => (p.Start, p.Name.Length + 1, Canonical(p.Name))), order);
        return RenderSource(method, Provider(key), method.Sql, registryParameters, registryColumns, Dialect, template, sourceColumns, order.Select(n => (n, creators[n])).ToList());
    }

    private const string Dialect = "global::OpenAutoMapper.Sql.Postgres.PostgresDialect.Instance";

    private static string? BuildReader(MethodModel method, DescriptionModel? described, bool? returnsRows, Action<DiagnosticDescriptor, string[]> report, List<string> columns, List<RegistryColumn> registry, ref ReturnKind mode, List<SourceColumn>? sourceColumns = null)
    {
        var element = method.Element;
        if (element is null)
        {
            return null;
        }

        if (returnsRows == false)
        {
            if (mode == ReturnKind.Scalar && element.ScalarKind == ClrKind.Int32 && !element.ScalarNullable)
            {
                mode = ReturnKind.RowCount;
                return null;
            }

            report(SqlDiagnostics.InvalidMethod, new[] { method.QueryName, "its SQL returns no rows, so the method must return Task (or Task<int> for the number of rows it changed)" });
            return null;
        }

        var query = Literal(method.QueryName);
        if (!element.IsRow)
        {
            string? type = null;
            if (described is not null)
            {
                if (described.Columns.Count != 1)
                {
                    report(SqlDiagnostics.InvalidMethod, new[] { method.QueryName, $"a scalar result needs exactly one result column, the SQL returns {described.Columns.Count}" });
                    return null;
                }

                var column = described.Columns[0];
                type = column.Type;
                CheckColumn(method, column, element.ScalarKind, ClrKind.Unsupported, element.TypeName, element.ScalarNullable, true, "result", report);
                registry.Add(new RegistryColumn(column.Name, column.Type, Target(element.ScalarKind, element.ScalarNullable), Nullability(column.Nullable)));
            }
            else
            {
                registry.Add(new RegistryColumn("", "", Target(element.ScalarKind, element.ScalarNullable), ""));
            }

            // A single scalar reads column 0 and NULL (or no row) is the type's default, as with ExecuteScalar. Each element
            // of a list of scalars is read as a member is: NULL only into a nullable element, unless the column can't be NULL.
            var onNull = element.ScalarNullable ? NullRead.Null
                : mode == ReturnKind.Scalar ? NullRead.Default
                : described?.Columns[0].Nullable == false ? NullRead.Never
                : NullRead.Throw;
            var columnName = described?.Columns[0].Name ?? "";
            return $"static __reader => {Read(element.ScalarKind, element.TypeName, "0", type, onNull, query, columnName)}";
        }

        var members = element.Members.Items;
        var bindable = members.Where(m => !m.IsIgnored).ToList();
        foreach (var navigation in members.Where(m => m.IgnoredAsNavigation))
        {
            report(SqlDiagnostics.NavigationIgnored, new[] { method.QueryName, navigation.Name, element.TypeName.Replace("global::", "") });
        }

        var bindings = new List<(MemberModel Member, int Ordinal, string? Type, bool? Nullable)>();
        var byName = described is null;
        if (described is not null)
        {
            foreach (var column in described.Columns)
            {
                if (column.Name == "?column?")
                {
                    report(SqlDiagnostics.UnaliasedExpression, new[] { method.QueryName, "?column?" });
                    continue;
                }

                if (columns.Any(c => SqlColumnNames.Match(c, column.Name)))
                {
                    report(SqlDiagnostics.DuplicateResultColumn, new[] { method.QueryName, column.Name });
                    continue;
                }

                var member = bindable.FirstOrDefault(m => m.ColumnName is { } cn && string.Equals(cn, column.Name, StringComparison.OrdinalIgnoreCase))
                    ?? bindable.FirstOrDefault(m => m.ColumnName is null && SqlColumnNames.Match(m.Name, column.Name));
                if (member is null)
                {
                    // A column selected into a member left out as a navigation: its type doesn't fit (OMSQL012, as without
                    // the opt-in), not "no member".
                    if (members.FirstOrDefault(m => m.IgnoredAsNavigation && MatchesColumn(m, column.Name)) is { } navigation)
                    {
                        CheckColumn(method, column, navigation.Kind, navigation.ElementKind, navigation.TypeName, navigation.IsNullable, navigation.NullableKnown, navigation.Name, report);
                        continue;
                    }

                    report(SqlDiagnostics.ColumnWithoutMember, new[] { method.QueryName, column.Name, element.TypeName });
                    continue;
                }

                CheckColumn(method, column, member.Kind, member.ElementKind, member.TypeName, member.IsNullable, member.NullableKnown, member.Name, report);
                sourceColumns?.Add(new SourceColumn(member.Name, column.Name, column.Type, column.Nullable != false));
                bindings.Add((member, columns.Count, column.Type, column.Nullable));
                columns.Add(column.Name);
                registry.Add(new RegistryColumn(column.Name, column.Type, Target(member.Kind, member.IsNullable), Nullability(column.Nullable)));
            }

            foreach (var member in bindable)
            {
                if (!described.Columns.Any(c => MatchesColumn(member, c.Name)))
                {
                    report(SqlDiagnostics.MemberWithoutColumn, MemberWithoutColumnArguments(method, element, member));
                }
            }
        }
        else
        {
            // Not described: members map to columns by name, resolved once per result and checked when it runs.
            foreach (var member in bindable)
            {
                if (member.Kind == ClrKind.Unsupported)
                {
                    report(SqlDiagnostics.TypeMismatch, new[] { method.QueryName, member.Name, "?", member.Name, member.TypeName });
                    continue;
                }

                var expectedName = member.ColumnName ?? member.Name;
                bindings.Add((member, columns.Count, null, null));
                columns.Add(expectedName);
                registry.Add(new RegistryColumn(expectedName, "", Target(member.Kind, member.IsNullable), ""));
            }
        }

        if (method.ReturnKind == ReturnKind.Source)
        {
            return null;   // OData writes a source's rows as JSON; T is never constructed (ADR 0004 D8).
        }

        string Ordinal(int ordinal) => byName ? $"__o[{ordinal}]" : ordinal.ToString(CultureInfo.InvariantCulture);
        string ReadMember(MemberModel m, int ordinal, string? type, bool? columnNullable) =>
            Read(m.Kind, m.TypeName, Ordinal(ordinal), type, m.IsNullable ? NullRead.Null : columnNullable == false ? NullRead.Never : NullRead.Throw, query, m.Name);
        return Construct(element, members, byName, bindings.Select(b => (b.Member, ReadMember(b.Member, b.Ordinal, b.Type, b.Nullable))).ToList());
    }

    private static void CheckColumn(MethodModel method, DescriptionColumn column, ClrKind kind, ClrKind elementKind, string typeName, bool memberNullable, bool nullableKnown, string memberName, Action<DiagnosticDescriptor, string[]> report)
    {
        if (kind == ClrKind.Unsupported || !PgTypeNames.Fits(column.Type, kind.ToString(), elementKind.ToString()))
        {
            report(SqlDiagnostics.TypeMismatch, new[] { method.QueryName, column.Name, column.Type, memberName, typeName });
            return;
        }

        if (column.Nullable == true && nullableKnown && !memberNullable)
        {
            report(SqlDiagnostics.TypeMismatch, new[] { method.QueryName, column.Name, column.Type + " NULL", memberName, typeName + " (not nullable)" });
        }
    }

    private enum NullRead
    {
        /// <summary>The column can't be NULL: read it.</summary>
        Never,

        /// <summary>NULL becomes null (a nullable member).</summary>
        Null,

        /// <summary>NULL becomes the type's default (a scalar, as ExecuteScalar).</summary>
        Default,

        /// <summary>NULL throws UnexpectedNullException (a non-nullable member the database can't promise).</summary>
        Throw,
    }

    private static string Read(ClrKind kind, string typeName, string ordinal, string? columnType, NullRead onNull, string query, string column)
    {
        // Use non-generic typed getters on DbDataReader for standard primitives to avoid generic virtual dispatch
        // (GetFieldValue<T>) on every column read and trim Native AOT generic metadata.
        var read = kind switch
        {
            ClrKind.Boolean => $"__reader.GetBoolean({ordinal})",
            ClrKind.Byte => $"checked((byte)__reader.GetInt16({ordinal}))",
            ClrKind.Int16 => $"__reader.GetInt16({ordinal})",
            ClrKind.Int32 => $"__reader.GetInt32({ordinal})",
            ClrKind.Int64 => $"__reader.GetInt64({ordinal})",
            ClrKind.Decimal => $"__reader.GetDecimal({ordinal})",
            ClrKind.Double => $"__reader.GetDouble({ordinal})",
            ClrKind.Single => $"__reader.GetFloat({ordinal})",
            ClrKind.String => $"__reader.GetString({ordinal})",
            ClrKind.DateTime => $"__reader.GetDateTime({ordinal})",
            ClrKind.Guid => $"__reader.GetGuid({ordinal})",
            // Undescribed, an enum is read as int (its column's integer type when described).
            ClrKind.Enum => PgTypes.EnumStorage(columnType) switch
            {
                "short" => $"checked(({typeName})__reader.GetInt16({ordinal}))",
                "long" => $"checked(({typeName})__reader.GetInt64({ordinal}))",
                _ => $"checked(({typeName})__reader.GetInt32({ordinal}))",
            },
            _ => $"__reader.GetFieldValue<{typeName}>({ordinal})",
        };

        return onNull switch
        {
            NullRead.Null => $"__reader.IsDBNull({ordinal}) ? null : {read}",
            NullRead.Default => $"__reader.IsDBNull({ordinal}) ? default : {read}",
            NullRead.Throw => $"__reader.IsDBNull({ordinal}) ? {Shape}.NullColumn<{typeName}>({query}, {Literal(column)}) : {read}",
            _ => read,
        };
    }

    private const string GeneratedCode = "[global::System.CodeDom.Compiler.GeneratedCode(\"OpenAutoMapper.Sql.Postgres.Generator\", \"1.4.1\")]";

    private static string Stub(MethodModel method) => EmitText.Stub(method, GeneratedCode);

    private static string Render(MethodModel method, string sql, string commandSql, List<string> parameters, List<RegistryParameter> registryParameters, List<string> columns, List<RegistryColumn> registryColumns, string? reader, ReturnKind mode, string key, bool byName) =>
        RenderMethod(method, Provider(key), sql, commandSql, parameters, registryParameters, columns, registryColumns, reader, mode, byName);

    private static ProviderEmit Provider(string key) =>
        new(GeneratedCode, "global::Npgsql.NpgsqlCommand", "ExecuteNonQueryAsync", $", Provider = \"postgres\", DescriptionKey = \"{key}\"", "global::OpenAutoMapper.Sql.Postgres.PostgresExecution", "ExecuteNonQueryValueTaskAsync");

    /// <summary>
    /// The key a description must carry to apply: a 64-bit FNV-1a hash of the SQL and of each parameter's name and the
    /// type it is sent as. It is a staleness check, not a security boundary; the CLI copies it from [SqlQuery].
    /// </summary>
    internal static string DescriptionKey(string sql, IEnumerable<string> parameters)
    {
        unchecked
        {
            var hash = 14695981039346656037UL;
            // Line endings don't count: a checkout on Windows turns a multi-line literal's LF into CRLF, and the
            // description written on another system must still apply (CRLF and a lone CR hash as LF).
            void Add(string text)
            {
                for (var i = 0; i < text.Length; i++)
                {
                    var c = text[i];
                    if (c == '\r')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '\n')
                        {
                            continue;
                        }

                        c = '\n';
                    }

                    hash = (hash ^ c) * 1099511628211UL;
                }

                hash = (hash ^ 0x1F) * 1099511628211UL;
            }

            Add(sql);
            foreach (var parameter in parameters)
            {
                Add(parameter);
            }

            return hash.ToString("x16", CultureInfo.InvariantCulture);
        }
    }

    // "global::System.Collections.Generic.IReadOnlyList<int>" → "int".
    private static string ElementTypeName(string typeName)
    {
        var open = typeName.IndexOf('<');
        return open < 0 ? typeName.TrimEnd('[', ']') : typeName.Substring(open + 1, typeName.Length - open - 2);
    }
}
