using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;

namespace OpenAutoMapper.Sql.SqlServer.Generator;

internal static class SqlEmitter
{
    private const string Execution = "global::OpenAutoMapper.Sql.SqlExecution";
    private const string SqlParameter = "global::Microsoft.Data.SqlClient.SqlParameter";
    private const string SqlDbType = "global::System.Data.SqlDbType";
    private const string DbNull = "global::System.DBNull.Value";

    public static void Emit(SourceProductionContext context, MethodModel method, BoundSql bind)
    {
        var diagnostics = new List<Diagnostic>();
        void Report(DiagnosticDescriptor descriptor, params string[] args) =>
            diagnostics.Add(Diagnostic.Create(descriptor, method.Location.ToLocation(), args.Cast<object>().ToArray()));

        foreach (var error in method.ShapeErrors.Items)
        {
            context.ReportDiagnostic(Diagnostic.Create(SqlDiagnostics.ById(error.Id), error.Location.ToLocation(), error.Arguments.Items.Cast<object>().ToArray()));
        }

        if (method.ShapeErrors.Count > 0)
        {
            // ADR 0001 D5: always a body, so the build shows OMSQL002 and not CS8795 as well. It throws.
            if (method.CanStub)
            {
                context.AddSource(method.HintName, Render(method, true, method.Sql, new List<string>(), new List<(string, string, bool, bool)>(), new List<string>(), new List<(string, string, string, string)>(), null, method.ReturnKind));
            }

            return;
        }

        string source;
        try
        {
            if (bind.Failure is not null)
            {
                throw new InvalidOperationException(bind.Failure);
            }

            source = EmitBody(method, bind, diagnostics, Report);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A generator bug must not take down every other method: report it, keep this one compiling.
            diagnostics.Clear();
            Report(SqlDiagnostics.GeneratorFailure, method.QueryName, exception.GetType().Name + ": " + exception.Message);
            source = Render(method, true, method.Sql, new List<string>(), new List<(string, string, bool, bool)>(), new List<string>(), new List<(string, string, string, string)>(), null, method.ReturnKind);
        }

        foreach (var diagnostic in diagnostics)
        {
            context.ReportDiagnostic(diagnostic);
        }

        context.AddSource(method.HintName, source);
    }

    private static string EmitBody(MethodModel method, BoundSql bind, List<Diagnostic> diagnostics, Action<DiagnosticDescriptor, string[]> Report)
    {
        if (!method.SqlIsLiteral)
        {
            Report(SqlDiagnostics.NonLiteralSql, new[] { method.QueryName });
        }

        if (bind.ParseError is not null)
        {
            Report(SqlDiagnostics.ParseError, new[] { method.QueryName, bind.ParseError });
        }

        foreach (var error in bind.Errors)
        {
            Report(SqlDiagnostics.ById(error.Id), new[] { method.QueryName }.Concat(error.Arguments).ToArray());
        }

        var parameterCode = new List<string>();
        var registryParameters = new List<(string Name, string Type, bool IsTable, bool IsExplicit)>();
        if (bind.ParseError is null)
        {
            BindParameters(method, bind, Report, parameterCode, registryParameters);
        }

        var columns = new List<string>();
        var registryColumns = new List<(string Name, string Type, string Target, string Nullability)>();
        string? reader = null;
        var mode = method.ReturnKind;
        if (bind.ParseError is null && mode is not ReturnKind.Execute and not ReturnKind.None)
        {
            reader = BuildReader(method, bind, Report, columns, registryColumns, ref mode);
        }

        if (method.NullableResultRequired)
        {
            Report(SqlDiagnostics.NullableResultRequired, new[] { method.QueryName, (method.ElementType ?? "T").TrimEnd('?') });
        }

        return Render(method, diagnostics.Count > 0, bind.RewrittenSql ?? method.Sql, parameterCode, registryParameters, columns, registryColumns, reader, mode);
    }

    private static void BindParameters(MethodModel method, BoundSql bind, Action<DiagnosticDescriptor, string[]> report, List<string> code, List<(string Name, string Type, bool IsTable, bool IsExplicit)> registry)
    {
        var declared = new HashSet<string>(method.Parameters.Items.Select(p => "@" + p.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var sqlParameter in bind.Parameters)
        {
            if (!declared.Contains(sqlParameter))
            {
                report(SqlDiagnostics.SqlParameterNotDeclared, new[] { method.QueryName, sqlParameter });
            }
        }

        foreach (var parameter in method.Parameters.Items)
        {
            var sqlName = bind.Parameters.FirstOrDefault(p => string.Equals(p, "@" + parameter.Name, StringComparison.OrdinalIgnoreCase));
            if (sqlName is null)
            {
                report(SqlDiagnostics.MethodParameterUnused, new[] { method.QueryName, parameter.Name });
                continue;
            }

            var valueName = Identifier(parameter.Name);
            if (bind.IsTableParameter(sqlName) || parameter.IsTableType || parameter.Kind is ClrKind.TableOfInt32 or ClrKind.TableOfInt64 or ClrKind.TableOfGuid or ClrKind.TableOfRecords)
            {
                if (!parameter.IsTableType || parameter.SqlParamStoreType is null)
                {
                    report(SqlDiagnostics.ParameterTypeUnresolved, new[] { method.QueryName, parameter.Name });
                    continue;
                }

                var rows = parameter.Kind switch
                {
                    ClrKind.TableOfInt32 => $"global::OpenAutoMapper.Sql.SqlServer.SqlServerTvp.Ints({valueName})",
                    ClrKind.TableOfInt64 => $"global::OpenAutoMapper.Sql.SqlServer.SqlServerTvp.BigInts({valueName})",
                    ClrKind.TableOfGuid => $"global::OpenAutoMapper.Sql.SqlServer.SqlServerTvp.Guids({valueName})",
                    ClrKind.TableOfRecords => valueName,
                    _ => null,
                };
                if (rows is null)
                {
                    report(SqlDiagnostics.UnsupportedParameterType, new[] { method.QueryName, parameter.Name, "table-valued parameters take IEnumerable<int>, IEnumerable<long>, IEnumerable<Guid> or IEnumerable<SqlDataRecord>" });
                    continue;
                }

                code.Add($"__command.Parameters.Add(global::OpenAutoMapper.Sql.SqlServer.SqlServerParameters.Structured(\"{sqlName}\", \"{Escape(parameter.SqlParamStoreType)}\", {rows}));");
                registry.Add((sqlName, parameter.SqlParamStoreType, true, true));
                continue;
            }

            if (parameter.SqlParamStoreType is null && bind.TryGetConflict(sqlName, out var conflicting))
            {
                report(SqlDiagnostics.ConflictingParameterTypes, new[] { method.QueryName, parameter.Name, conflicting });
                continue;
            }

            var storeText = parameter.SqlParamStoreType ?? (bind.TryGetBinding(sqlName, out var bound) ? bound : null);
            if (storeText is null)
            {
                report(SqlDiagnostics.ParameterTypeUnresolved, new[] { method.QueryName, parameter.Name });
                continue;
            }

            if (!StoreType.TryParse(storeText, out var store))
            {
                report(SqlDiagnostics.UnknownStoreType, new[] { method.QueryName, storeText });
                continue;
            }

            if (parameter.Kind == ClrKind.Unsupported)
            {
                report(SqlDiagnostics.UnsupportedParameterType, new[] { method.QueryName, parameter.Name, parameter.TypeName });
                continue;
            }

            if (!store.Fits(parameter.Kind, parameter.EnumUnderlying))
            {
                report(SqlDiagnostics.TypeMismatch, new[] { method.QueryName, sqlName, storeText, parameter.Name, parameter.TypeName });
                continue;
            }

            var value = parameter.Kind == ClrKind.Enum
                ? parameter.IsNullable
                    ? $"{valueName}.HasValue ? (object)({parameter.EnumUnderlying}){valueName}.Value : {DbNull}"
                    : $"({parameter.EnumUnderlying}){valueName}"
                : parameter.IsNullable || parameter.Kind is ClrKind.String or ClrKind.Bytes
                    ? $"({(method.NullableEnabled ? "object?" : "object")}){valueName} ?? {DbNull}"
                    : valueName;

            var settings = new StringBuilder();
            if (store.Size > 0 && parameter.Kind is ClrKind.String or ClrKind.Bytes)
            {
                // SqlClient silently truncates a value longer than Size; widen instead, so a long value
                // fails to match (or fails to insert) rather than matching its truncated prefix.
                var widened = store.SqlDbType switch
                {
                    "Char" or "Binary" => 8000,
                    "NChar" => 4000,
                    _ => -1,
                };
                settings.Append($"Size = global::OpenAutoMapper.Sql.SqlServer.SqlServerParameters.SizeFor({valueName}, {store.Size}, {widened}), ");
            }
            else if (store.Size != 0)
            {
                settings.Append($"Size = {store.Size}, ");
            }

            if (store.SqlDbType == "Decimal")
            {
                settings.Append($"Precision = {store.Precision}, Scale = {store.Scale}, ");
            }
            else if (store.SqlDbType is "DateTime2" or "DateTimeOffset" or "Time")
            {
                settings.Append($"Scale = {store.Scale}, ");
            }

            code.Add($"__command.Parameters.Add(new {SqlParameter}(\"{sqlName}\", {SqlDbType}.{store.SqlDbType}) {{ {settings}Value = {value} }});");
            registry.Add((sqlName, storeText, false, parameter.SqlParamStoreType is not null));
        }
    }

    private static string? BuildReader(MethodModel method, BoundSql bind, Action<DiagnosticDescriptor, string[]> report, List<string> columns, List<(string Name, string Type, string Target, string Nullability)> registry, ref ReturnKind mode)
    {
        var element = method.Element;
        if (element is null)
        {
            return null;
        }

        if (bind.Shape == ResultShape.None)
        {
            var wantsCount = mode == ReturnKind.Scalar && element.ScalarKind == ClrKind.Int32 && !element.ScalarNullable;
            if (wantsCount && bind.RowCountApplies)
            {
                mode = ReturnKind.RowCount;
                return null;
            }

            if (wantsCount && bind.HasDataModification)
            {
                report(SqlDiagnostics.InvalidMethod, new[] { method.QueryName, "Task<int> returns the row count of the statement that runs last, so the SQL must end with INSERT, UPDATE, DELETE or MERGE (in both branches of an IF/ELSE, outside TRY/CATCH and loops); PRINT, SET and COMMIT reset the count. Return Task, or move the rest to C#" });
                return null;
            }

            report(SqlDiagnostics.InvalidMethod, new[] { method.QueryName, "its SQL returns no rows, so the method must return Task (or Task<int> for a row count of a data modification)" });
            return null;
        }

        if (!element.IsRow)
        {
            if (bind.Shape == ResultShape.Known)
            {
                if (bind.Columns.Count != 1)
                {
                    report(SqlDiagnostics.InvalidMethod, new[] { method.QueryName, $"a scalar result needs exactly one result column, the SQL returns {bind.Columns.Count}" });
                    return null;
                }

                CheckColumn(method, bind.Columns[0], element.ScalarKind, element.TypeName, element.ScalarNullable, true, null, "result", report);
                registry.Add((bind.Columns[0].Name, bind.Columns[0].StoreType ?? "", Target(element.ScalarKind, element.ScalarNullable), Nullability(bind.Columns[0].Nullable)));
            }
            else
            {
                registry.Add(("", "", Target(element.ScalarKind, element.ScalarNullable), ""));
            }

            // Scalars read the first column by position through the same typed reads as rows (a plain
            // ExecuteScalar cast fails for DateOnly, TimeOnly or a tinyint enum). A NULL in a
            // non-nullable value-type single scalar gives default, like ExecuteScalar; declare T? to tell them apart.
            return $"static (__reader, __o) => {Read(element.ScalarKind, element.TypeName, element.ScalarNullable, "0", defaultOnNull: mode == ReturnKind.Scalar)}";
        }

        var members = element.Members.Items;
        List<(MemberModel Member, int Ordinal)> bindings = new();
        if (bind.Shape == ResultShape.Known)
        {
            foreach (var column in bind.Columns)
            {
                if (column.UnnamedExpression is not null)
                {
                    report(SqlDiagnostics.UnaliasedExpression, new[] { method.QueryName, column.UnnamedExpression });
                    continue;
                }

                if (columns.Contains(column.Name, StringComparer.OrdinalIgnoreCase))
                {
                    report(SqlDiagnostics.DuplicateResultColumn, new[] { method.QueryName, column.Name });
                    continue;
                }

                var member = members.FirstOrDefault(m => string.Equals(m.Name, column.Name, StringComparison.OrdinalIgnoreCase));
                if (member is null)
                {
                    report(SqlDiagnostics.ColumnWithoutMember, new[] { method.QueryName, column.Name, element.TypeName });
                    continue;
                }

                CheckColumn(method, column, member.Kind, member.TypeName, member.IsNullable, member.NullableKnown, null, member.Name, report);
                bindings.Add((member, columns.Count));
                columns.Add(column.Name);
                registry.Add((column.Name, column.StoreType ?? "", Target(member.Kind, member.IsNullable), Nullability(column.Nullable)));
            }

            // With '*' or an unnamed expression the full column list isn't known; those are reported already.
            var complete = !bind.HasStar && bind.Columns.All(c => c.UnnamedExpression is null);
            foreach (var member in complete ? members : Enumerable.Empty<MemberModel>())
            {
                if (!bind.Columns.Any(c => string.Equals(c.Name, member.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    report(SqlDiagnostics.MemberWithoutColumn, new[] { method.QueryName, member.Name, element.TypeName });
                }
            }
        }
        else
        {
            // Procedure results aren't known at build time: map members by name, checked at runtime
            // (missing columns throw ShapeMismatchException) and by the schema check in tests.
            foreach (var member in members)
            {
                if (member.Kind == ClrKind.Unsupported)
                {
                    report(SqlDiagnostics.TypeMismatch, new[] { method.QueryName, member.Name, "?", member.Name, member.TypeName });
                    continue;
                }

                bindings.Add((member, columns.Count));
                columns.Add(member.Name);
                registry.Add((member.Name, "", Target(member.Kind, member.IsNullable), ""));
            }
        }

        if (element.UseConstructor)
        {
            var arguments = members.Select(m =>
            {
                var bound = bindings.FirstOrDefault(b => b.Member.Equals(m));
                return bound.Member is null ? "default!" : Read(m.Kind, m.TypeName, m.IsNullable, $"__o[{bound.Ordinal}]");
            });
            return $"static (__reader, __o) => new {element.TypeName}({string.Join(", ", arguments)})";
        }

        var initializers = bindings.Select(b => $"{b.Member.Name} = {Read(b.Member.Kind, b.Member.TypeName, b.Member.IsNullable, $"__o[{b.Ordinal}]")}");
        return $"static (__reader, __o) => new {element.TypeName} {{ {string.Join(", ", initializers)} }}";
    }

    private static void CheckColumn(MethodModel method, ResultColumn column, ClrKind kind, string typeName, bool memberNullable, bool nullableKnown, string? enumUnderlying, string memberName, Action<DiagnosticDescriptor, string[]> report)
    {
        if (kind == ClrKind.Unsupported)
        {
            report(SqlDiagnostics.TypeMismatch, new[] { method.QueryName, column.Name, column.StoreType ?? "?", memberName, typeName });
            return;
        }

        if (column.StoreType is { Length: > 0 } text)
        {
            if (!StoreType.TryParse(text, out var store))
            {
                report(SqlDiagnostics.UnknownStoreType, new[] { method.QueryName, text });
                return;
            }

            // Enum members carry their underlying type in TypeName's enum; accept numeric columns for enums.
            var fits = kind == ClrKind.Enum
                ? store.Name is "tinyint" or "smallint" or "int" or "bigint"
                : store.Fits(kind, enumUnderlying);
            if (!fits)
            {
                report(SqlDiagnostics.TypeMismatch, new[] { method.QueryName, column.Name, text, memberName, typeName });
                return;
            }
        }

        if (column.Nullable == true && nullableKnown && !memberNullable)
        {
            report(SqlDiagnostics.TypeMismatch, new[] { method.QueryName, column.Name, (column.StoreType ?? "") + " NULL", memberName, typeName + " (not nullable)" });
        }
    }

    private static string Read(ClrKind kind, string typeName, bool nullable, string ordinal, bool defaultOnNull = false)
    {
        var read = kind switch
        {
            ClrKind.Boolean => $"__reader.GetBoolean({ordinal})",
            ClrKind.Byte => $"__reader.GetByte({ordinal})",
            ClrKind.Int16 => $"__reader.GetInt16({ordinal})",
            ClrKind.Int32 => $"__reader.GetInt32({ordinal})",
            ClrKind.Int64 => $"__reader.GetInt64({ordinal})",
            ClrKind.Decimal => $"__reader.GetDecimal({ordinal})",
            ClrKind.Double => $"__reader.GetDouble({ordinal})",
            ClrKind.Single => $"__reader.GetFloat({ordinal})",
            ClrKind.String => $"__reader.GetString({ordinal})",
            ClrKind.DateTime => $"__reader.GetDateTime({ordinal})",
            ClrKind.DateOnly => $"__reader.GetFieldValue<global::System.DateOnly>({ordinal})",
            ClrKind.DateTimeOffset => $"__reader.GetFieldValue<global::System.DateTimeOffset>({ordinal})",
            ClrKind.TimeSpan => $"__reader.GetFieldValue<global::System.TimeSpan>({ordinal})",
            ClrKind.TimeOnly => $"__reader.GetFieldValue<global::System.TimeOnly>({ordinal})",
            ClrKind.Guid => $"__reader.GetGuid({ordinal})",
            ClrKind.Bytes => $"__reader.GetFieldValue<byte[]>({ordinal})",
            ClrKind.Enum => $"({typeName})global::System.Convert.ToInt64(__reader.GetValue({ordinal}), global::System.Globalization.CultureInfo.InvariantCulture)",
            _ => "default!",
        };

        return nullable ? $"__reader.IsDBNull({ordinal}) ? null : {read}"
            : defaultOnNull ? $"__reader.IsDBNull({ordinal}) ? default : {read}"
            : read;
    }

    // '\n' on every OS, so generated code (and its snapshots) is the same everywhere.
    private static void Line(StringBuilder sb, string text) => sb.Append(text).Append('\n');

    private static string Nullability(bool? nullable) => nullable switch
    {
        true => "null",
        false => "not null",
        _ => "",
    };

    private static string Target(ClrKind kind, bool nullable) => kind + (nullable ? "?" : "");

    private static string Render(MethodModel method, bool stub, string sql, List<string> parameters, List<(string Name, string Type, bool IsTable, bool IsExplicit)> registryParameters, List<string> columns, List<(string Name, string Type, string Target, string Nullability)> registryColumns, string? reader, ReturnKind mode)
    {
        var sb = new StringBuilder();
        Line(sb, "// <auto-generated/>");

        // The consumer's nullable context: a #nullable enable file would make an oblivious
        // Task<Row> declaration non-nullable and warn on the row-or-null implementation.
        Line(sb, method.NullableEnabled ? "#nullable enable" : "#nullable disable");
        if (!stub && !method.IsReader)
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
                .Append(", ParameterIsTable = new bool[] { ").Append(string.Join(", ", registryParameters.Select(p => p.IsTable ? "true" : "false"))).Append(" }")
                .Append(", ParameterIsExplicit = new bool[] { ").Append(string.Join(", ", registryParameters.Select(p => p.IsExplicit ? "true" : "false"))).Append(" }")
                .Append(", ColumnNames = ").Append(StringArray(registryColumns.Select(c => c.Name)))
                .Append(", ColumnTypes = ").Append(StringArray(registryColumns.Select(c => c.Type)))
                .Append(", ColumnTargets = ").Append(StringArray(registryColumns.Select(c => c.Target)))
                .Append(", ColumnNullability = ").Append(StringArray(registryColumns.Select(c => c.Nullability)))
                .Append(")]\n");
        }

        sb.Append('\n');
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

        var columnsField = "__oam_columns_" + Sanitize(method.HintName);
        if (!stub && columns.Count > 0)
        {
            Line(sb, $"{indent}private static readonly string[] {columnsField} = new string[] {{ {string.Join(", ", columns.Select(Literal))} }};");
            sb.Append('\n');
        }

        Line(sb, $"{indent}[global::System.CodeDom.Compiler.GeneratedCode(\"OpenAutoMapper.Sql.SqlServer.Generator\", \"1.1.0\")]");
        Line(sb, $"{indent}{method.Signature}");
        Line(sb, $"{indent}{{");
        var body = indent + "    ";
        if (stub)
        {
            Line(sb, $"{body}throw new global::System.InvalidOperationException(\"The SQL of {Escape(method.QueryName)} has build errors (OMSQL diagnostics).\");");
        }
        else
        {
            Line(sb, method.IsReader
                ? $"{body}var __command = {Identifier(method.SessionParameter)};"
                : $"{body}var __command = {Identifier(method.SessionParameter)}.CreateCommand({Literal(sql)});");
            foreach (var line in parameters)
            {
                Line(sb, $"{body}{line}");
            }

            var ct = Identifier(method.CancellationParameter);
            var columnsArgument = columns.Count > 0 ? columnsField : "global::System.Array.Empty<string>()";
            var name = Literal(method.QueryName);
            var call = mode switch
            {
                ReturnKind.Execute => $"{Execution}.ExecuteAsync(__command, {ct})",
                ReturnKind.Scalar => $"{Execution}.QueryFirstOrDefaultAsync<{method.ElementType}>(__command, {columnsArgument}, {name}, {reader}, {ct})",
                ReturnKind.RowCount => $"global::OpenAutoMapper.Sql.SqlServer.SqlServerExecution.RowCountAsync((global::Microsoft.Data.SqlClient.SqlCommand)__command, {ct})",
                ReturnKind.FirstOrDefault => $"{Execution}.QueryFirstOrDefaultAsync<{method.ElementType}>(__command, {columnsArgument}, {name}, {reader}, {ct})",
                ReturnKind.List => $"{Execution}.QueryListAsync<{method.ElementType}>(__command, {columnsArgument}, {name}, {reader}, {ct})",
                _ => "throw new global::System.NotSupportedException()",
            };
            Line(sb, $"{body}return {call};");
        }

        Line(sb, $"{indent}}}");
        foreach (var _ in method.TypeDeclarations.Items)
        {
            indent = indent.Substring(4);
            Line(sb, $"{indent}}}");
        }

        if (method.Namespace is not null)
        {
            Line(sb, "}");
        }

        return sb.ToString();
    }

    private static string StringArray(IEnumerable<string> values) => "new string[] { " + string.Join(", ", values.Select(Literal)) + " }";

    private static string Literal(string value) => "@\"" + value.Replace("\"", "\"\"") + "\"";

    private static string Escape(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static string Identifier(string name) => Microsoft.CodeAnalysis.CSharp.SyntaxFacts.GetKeywordKind(name) != Microsoft.CodeAnalysis.CSharp.SyntaxKind.None ? "@" + name : name;

    private static string Sanitize(string value) => new string(value.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
}
