using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using OpenAutoMapper.Sql.Generators;

namespace OpenAutoMapper.Sql.Postgres.Generator;

internal static class PostgresEmitter
{
    private const string Execution = "global::OpenAutoMapper.Sql.SqlExecution";
    private const string Shape = "global::OpenAutoMapper.Sql.SqlShape";
    private const string DbType = "global::NpgsqlTypes.NpgsqlDbType";

    public static void Emit(SourceProductionContext context, MethodModel method, bool ambiguous, DescriptionModel? description)
    {
        foreach (var error in method.ShapeErrors.Items)
        {
            context.ReportDiagnostic(Diagnostic.Create(SqlDiagnostics.ById(error.Id), error.Location.ToLocation(), error.Arguments.Items.Cast<object>().ToArray()));
        }

        if (ambiguous)
        {
            // The SQL Server generator writes it (ADR 0003 D5); this one only says so.
            context.ReportDiagnostic(Diagnostic.Create(SqlDiagnostics.AmbiguousProvider, method.Location.ToLocation(), method.QueryName));
            return;
        }

        if (method.ShapeErrors.Count > 0)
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
            source = EmitBody(method, description, Report, () => diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error));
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

    private static string EmitBody(MethodModel method, DescriptionModel? description, Action<DiagnosticDescriptor, string[]> report, Func<bool> hasErrors)
    {
        if (method.IsReader)
        {
            var readerColumns = new List<string>();
            var readerMode = method.ReturnKind;
            var reader = BuildReader(method, null, null, report, readerColumns, new List<(string, string, string, string)>(), ref readerMode);
            return hasErrors() ? Stub(method) : Render(method, method.Sql, new List<string>(), new(), readerColumns, new(), reader, readerMode, "");
        }

        if (!method.SqlIsLiteral)
        {
            report(SqlDiagnostics.NonLiteralSql, new[] { method.QueryName });
        }

        var statements = PgSqlText.Scan(method.Sql);
        if (statements.Count == 0)
        {
            report(SqlDiagnostics.InvalidMethod, new[] { method.QueryName, "its SQL is empty" });
            return Stub(method);
        }

        var parameterCode = new List<string>();
        var registryParameters = new List<(string Name, string Type, string IsTable, string IsExplicit)>();
        BindParameters(method, statements, report, parameterCode, registryParameters);

        var key = DescriptionKey(method.Sql, registryParameters.Select(p => p.Name + ":" + p.Type));
        var described = description is not null && description.Key == key ? description : null;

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
        var registryColumns = new List<(string Name, string Type, string Target, string Nullability)>();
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
            report(SqlDiagnostics.NotDescribed, new[] { method.QueryName, description is null ? "has no description" : "changed since it was described" });
        }

        return Render(method, method.Sql, parameterCode, registryParameters, columns, registryColumns, readerCode, mode, key);
    }

    private static void BindParameters(MethodModel method, List<PgSqlText.Statement> statements, Action<DiagnosticDescriptor, string[]> report, List<string> code, List<(string Name, string Type, string IsTable, string IsExplicit)> registry)
    {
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

        foreach (var parameter in method.Parameters.Items)
        {
            if (!used.Contains(parameter.Name))
            {
                report(SqlDiagnostics.MethodParameterUnused, new[] { method.QueryName, parameter.Name });
                continue;
            }

            var name = Literal(parameter.Name);
            var value = Identifier(parameter.Name);
            var nullable = parameter.IsNullable;
            string clrType;
            string? dbType;
            string pgName;
            switch (parameter.Kind)
            {
                case ClrKind.Unsupported:
                case ClrKind.TableOfInt32 or ClrKind.TableOfInt64 or ClrKind.TableOfGuid or ClrKind.TableOfRecords:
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
                    var element = PgTypes.Scalar(parameter.ElementKind);
                    var elementName = PgTypes.ScalarName(parameter.ElementKind);
                    if (elementName is null)
                    {
                        report(SqlDiagnostics.UnsupportedParameterType, new[] { method.QueryName, parameter.Name, parameter.TypeName });
                        continue;
                    }

                    // Npgsql writes arrays and List<T>; other sequences are copied to an array once.
                    var isArrayOrList = parameter.TypeName.EndsWith("[]", StringComparison.Ordinal) || parameter.TypeName.StartsWith("global::System.Collections.Generic.List<", StringComparison.Ordinal);
                    if (isArrayOrList)
                    {
                        clrType = parameter.TypeName + (nullable && method.NullableEnabled ? "?" : "");
                    }
                    else
                    {
                        var elementType = ElementTypeName(parameter.TypeName);
                        clrType = elementType + "[]" + (nullable && method.NullableEnabled ? "?" : "");
                        value = nullable ? $"{value} is null ? null : global::System.Linq.Enumerable.ToArray({value})" : $"global::System.Linq.Enumerable.ToArray({value})";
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
            settings.Append("ParameterName = ").Append(name).Append(", ");
            if (explicitType is not null)
            {
                settings.Append("DataTypeName = ").Append(Literal(explicitType)).Append(", ");
                pgName = explicitType;
            }
            else if (dbType is not null)
            {
                settings.Append("NpgsqlDbType = ").Append(DbType).Append('.').Append(dbType).Append(", ");
            }

            code.Add($"__command.Parameters.Add(new global::Npgsql.NpgsqlParameter<{clrType}> {{ {settings}TypedValue = {value} }});");
            registry.Add((parameter.Name, pgName, "false", explicitType is null ? "false" : "true"));
        }
    }

    private static string? BuildReader(MethodModel method, DescriptionModel? described, bool? returnsRows, Action<DiagnosticDescriptor, string[]> report, List<string> columns, List<(string Name, string Type, string Target, string Nullability)> registry, ref ReturnKind mode)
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
                registry.Add((column.Name, column.Type, Target(element.ScalarKind, element.ScalarNullable), Nullability(column.Nullable)));
            }
            else
            {
                registry.Add(("", "", Target(element.ScalarKind, element.ScalarNullable), ""));
            }

            // A scalar reads column 0; NULL (or no row) is the type's default, as with ExecuteScalar.
            return $"static __reader => {Read(element.ScalarKind, element.TypeName, "0", type, element.ScalarNullable ? NullRead.Null : NullRead.Default, query, "")}";
        }

        var members = element.Members.Items;
        var bindable = members.Where(m => !m.IsIgnored).ToList();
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

                if (columns.Any(c => SameName(c, column.Name)))
                {
                    report(SqlDiagnostics.DuplicateResultColumn, new[] { method.QueryName, column.Name });
                    continue;
                }

                var member = bindable.FirstOrDefault(m => SameName(m.Name, column.Name));
                if (member is null)
                {
                    report(SqlDiagnostics.ColumnWithoutMember, new[] { method.QueryName, column.Name, element.TypeName });
                    continue;
                }

                CheckColumn(method, column, member.Kind, member.ElementKind, member.TypeName, member.IsNullable, member.NullableKnown, member.Name, report);
                bindings.Add((member, columns.Count, column.Type, column.Nullable));
                columns.Add(column.Name);
                registry.Add((column.Name, column.Type, Target(member.Kind, member.IsNullable), Nullability(column.Nullable)));
            }

            foreach (var member in bindable)
            {
                if (!described.Columns.Any(c => SameName(c.Name, member.Name)))
                {
                    report(SqlDiagnostics.MemberWithoutColumn, new[] { method.QueryName, member.Name, element.TypeName });
                }
            }
        }
        else
        {
            // Not described: members map to columns by name, resolved once per result and checked when it runs.
            foreach (var member in bindable)
            {
                if (member.Kind == ClrKind.Unsupported || member.Kind == ClrKind.Array && PgTypes.ScalarName(member.ElementKind) is null)
                {
                    report(SqlDiagnostics.TypeMismatch, new[] { method.QueryName, member.Name, "?", member.Name, member.TypeName });
                    continue;
                }

                bindings.Add((member, columns.Count, null, null));
                columns.Add(member.Name);
                registry.Add((member.Name, "", Target(member.Kind, member.IsNullable), ""));
            }
        }

        string Ordinal(int ordinal) => byName ? $"__o[{ordinal}]" : ordinal.ToString(CultureInfo.InvariantCulture);
        string ReadMember(MemberModel m, int ordinal, string? type, bool? columnNullable) =>
            Read(m.Kind, m.TypeName, Ordinal(ordinal), type, m.IsNullable ? NullRead.Null : columnNullable == false ? NullRead.Never : NullRead.Throw, query, m.Name, m.ElementKind);
        var lambdaParams = byName ? "(__reader, __o)" : "__reader";

        if (element.UseConstructor)
        {
            var omitIgnoredWithDefaults = members.Any(m => m.IsIgnored && m.HasDefaultValue);
            var arguments = new List<string>(members.Length);
            foreach (var m in members)
            {
                if (m.IsIgnored)
                {
                    if (!omitIgnoredWithDefaults)
                    {
                        arguments.Add("default!");
                    }

                    continue;
                }

                var bound = bindings.FirstOrDefault(b => b.Member.Equals(m));
                var expr = bound.Member is null ? "default!" : ReadMember(m, bound.Ordinal, bound.Type, bound.Nullable);
                arguments.Add(omitIgnoredWithDefaults ? $"{Identifier(m.Name)}: {expr}" : expr);
            }

            return $"static {lambdaParams} => new {element.TypeName}({string.Join(", ", arguments)})";
        }

        var initializers = bindings.Select(b => $"{b.Member.Name} = {ReadMember(b.Member, b.Ordinal, b.Type, b.Nullable)}");
        return $"static {lambdaParams} => new {element.TypeName} {{ {string.Join(", ", initializers)} }}";
    }

    /// <summary>
    /// A column meets a member when their names are equal ignoring case, or ignoring case and underscores
    /// (snake_case item_id meets ItemId), as SqlShape.ResolveOrdinals does when it runs.
    /// </summary>
    internal static bool SameName(string column, string member) =>
        string.Equals(column, member, StringComparison.OrdinalIgnoreCase)
        || string.Equals(column.Replace("_", ""), member.Replace("_", ""), StringComparison.OrdinalIgnoreCase);

    private static void CheckColumn(MethodModel method, DescribedColumn column, ClrKind kind, ClrKind elementKind, string typeName, bool memberNullable, bool nullableKnown, string memberName, Action<DiagnosticDescriptor, string[]> report)
    {
        if (kind == ClrKind.Unsupported || !PgTypes.Fits(column.Type, kind, elementKind))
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

    private static string Read(ClrKind kind, string typeName, string ordinal, string? columnType, NullRead onNull, string query, string column, ClrKind elementKind = ClrKind.Unsupported)
    {
        var read = kind switch
        {
            // Undescribed, an enum is read as int (its column's integer type when described).
            ClrKind.Enum => $"({typeName})__reader.GetFieldValue<{PgTypes.EnumStorage(columnType) ?? "int"}>({ordinal})",
            ClrKind.Byte => $"(byte)__reader.GetFieldValue<short>({ordinal})",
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

    private static string Render(MethodModel method, string sql, List<string> parameters, List<(string Name, string Type, string IsTable, string IsExplicit)> registryParameters, List<string> columns, List<(string Name, string Type, string Target, string Nullability)> registryColumns, string? reader, ReturnKind mode, string key)
    {
        var sb = new StringBuilder();
        Line(sb, "// <auto-generated/>");
        Line(sb, method.NullableEnabled ? "#nullable enable" : "#nullable disable");
        if (!method.IsReader)
        {
            var returns = mode switch
            {
                ReturnKind.FirstOrDefault => "row",
                ReturnKind.List => "rows",
                ReturnKind.Scalar => "scalar",
                ReturnKind.RowCount => "rowcount",
                _ => "none",
            };
            sb.Append("[assembly: global::OpenAutoMapper.Sql.SqlQueryAttribute(").Append(Literal(method.QueryName)).Append(", ").Append(Literal(sql))
                .Append(", Returns = \"").Append(returns).Append('"')
                .Append(", ParameterNames = ").Append(StringArray(registryParameters.Select(p => p.Name)))
                .Append(", ParameterTypes = ").Append(StringArray(registryParameters.Select(p => p.Type)))
                .Append(", ParameterIsTable = new bool[] { ").Append(string.Join(", ", registryParameters.Select(p => p.IsTable))).Append(" }")
                .Append(", ParameterIsExplicit = new bool[] { ").Append(string.Join(", ", registryParameters.Select(p => p.IsExplicit))).Append(" }")
                .Append(", ColumnNames = ").Append(StringArray(registryColumns.Select(c => c.Name)))
                .Append(", ColumnTypes = ").Append(StringArray(registryColumns.Select(c => c.Type)))
                .Append(", ColumnTargets = ").Append(StringArray(registryColumns.Select(c => c.Target)))
                .Append(", ColumnNullability = ").Append(StringArray(registryColumns.Select(c => c.Nullability)))
                .Append(", Provider = \"postgres\", DescriptionKey = \"").Append(key).Append('"')
                .Append(")]\n");
        }

        sb.Append('\n');
        var indent = Open(sb, method);
        var columnsField = "__oam_columns_" + Sanitize(method.HintName);
        if (columns.Count > 0)
        {
            Line(sb, $"{indent}private static readonly string[] {columnsField} = new string[] {{ {string.Join(", ", columns.Select(Literal))} }};");
            sb.Append('\n');
        }

        Line(sb, $"{indent}[global::System.CodeDom.Compiler.GeneratedCode(\"OpenAutoMapper.Sql.Postgres.Generator\", \"1.2.0\")]");
        Line(sb, $"{indent}{method.Signature}");
        Line(sb, $"{indent}{{");
        var body = indent + "    ";
        Line(sb, method.IsReader
            ? $"{body}var __command = {Identifier(method.SessionParameter)};"
            : parameters.Count > 0
                ? $"{body}var __command = (global::Npgsql.NpgsqlCommand){Identifier(method.SessionParameter)}.CreateCommand({Literal(sql)});"
                : $"{body}var __command = {Identifier(method.SessionParameter)}.CreateCommand({Literal(sql)});");
        foreach (var line in parameters)
        {
            Line(sb, $"{body}{line}");
        }

        var ct = Identifier(method.CancellationParameter);
        var name = Literal(method.QueryName);
        var call = mode switch
        {
            ReturnKind.Execute => $"{Execution}.ExecuteAsync(__command, {ct})",
            ReturnKind.RowCount => $"{Execution}.ExecuteNonQueryAsync(__command, {ct})",
            ReturnKind.Scalar => $"{Execution}.QueryFirstOrDefaultAsync<{method.ElementType}>(__command, {reader}, {ct})",
            ReturnKind.FirstOrDefault => columns.Count > 0
                ? $"{Execution}.QueryFirstOrDefaultAsync<{method.ElementType}>(__command, {columnsField}, {name}, {reader}, {ct})"
                : $"{Execution}.QueryFirstOrDefaultAsync<{method.ElementType}>(__command, {reader}, {ct})",
            ReturnKind.List => columns.Count > 0
                ? $"{Execution}.QueryListAsync<{method.ElementType}>(__command, {columnsField}, {name}, {reader}, {ct})"
                : $"{Execution}.QueryListAsync<{method.ElementType}>(__command, {reader}, {ct})",
            _ => "throw new global::System.NotSupportedException()",
        };
        Line(sb, $"{body}return {call};");
        Line(sb, $"{indent}}}");
        Close(sb, method, indent);
        return sb.ToString();
    }

    private static string Stub(MethodModel method)
    {
        var sb = new StringBuilder();
        Line(sb, "// <auto-generated/>");
        Line(sb, method.NullableEnabled ? "#nullable enable" : "#nullable disable");
        sb.Append('\n');
        var indent = Open(sb, method);
        Line(sb, $"{indent}[global::System.CodeDom.Compiler.GeneratedCode(\"OpenAutoMapper.Sql.Postgres.Generator\", \"1.2.0\")]");
        Line(sb, $"{indent}{method.Signature}");
        Line(sb, $"{indent}{{");
        Line(sb, $"{indent}    throw new global::System.InvalidOperationException(\"The SQL of {Escape(method.QueryName)} has build errors (OMSQL diagnostics).\");");
        Line(sb, $"{indent}}}");
        Close(sb, method, indent);
        return sb.ToString();
    }

    private static string Open(StringBuilder sb, MethodModel method)
    {
        var indent = "";
        if (method.Namespace is not null)
        {
            Line(sb, $"namespace {method.Namespace}");
            Line(sb, "{");
            indent = "    ";
        }

        foreach (var declaration in method.TypeDeclarations.Items)
        {
            Line(sb, $"{indent}{declaration}");
            Line(sb, $"{indent}{{");
            indent += "    ";
        }

        return indent;
    }

    private static void Close(StringBuilder sb, MethodModel method, string indent)
    {
        foreach (var _ in method.TypeDeclarations.Items)
        {
            indent = indent.Substring(4);
            Line(sb, $"{indent}}}");
        }

        if (method.Namespace is not null)
        {
            Line(sb, "}");
        }
    }

    /// <summary>
    /// The key a description must carry to apply: a 64-bit FNV-1a hash of the SQL and of each parameter's name and the
    /// type it is sent as. It is a staleness check, not a security boundary; the CLI copies it from [SqlQuery].
    /// </summary>
    internal static string DescriptionKey(string sql, IEnumerable<string> parameters)
    {
        unchecked
        {
            var hash = 14695981039346656037UL;
            void Add(string text)
            {
                foreach (var c in text)
                {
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

    private static string Nullability(bool? nullable) => nullable switch
    {
        true => "null",
        false => "not null",
        _ => "",
    };

    private static string Target(ClrKind kind, bool nullable) => kind + (nullable ? "?" : "");

    private static void Line(StringBuilder sb, string text) => sb.Append(text).Append('\n');

    private static string StringArray(IEnumerable<string> values) => "new string[] { " + string.Join(", ", values.Select(Literal)) + " }";

    private static string Literal(string value) => "@\"" + value.Replace("\"", "\"\"") + "\"";

    private static string Escape(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static string Identifier(string name) => Microsoft.CodeAnalysis.CSharp.SyntaxFacts.GetKeywordKind(name) != Microsoft.CodeAnalysis.CSharp.SyntaxKind.None ? "@" + name : name;

    private static string Sanitize(string value) => new string(value.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
}
