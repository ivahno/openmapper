using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;

using OpenAutoMapper.Sql.Generators;
using static OpenAutoMapper.Sql.Generators.EmitText;

namespace OpenAutoMapper.Sql.SqlServer.Generator;

internal static class SqlEmitter
{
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
                context.AddSource(method.HintName, Stub(method, GeneratedCode));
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
            source = Stub(method, GeneratedCode);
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

        // ADR 0004 D3: the base of a SqlSource<T> is one SELECT that OData can wrap.
        var source = method.ReturnKind == ReturnKind.Source;
        var baseProblem = false;
        if (source && bind.ParseError is null && bind.Base is { } baseQuery)
        {
            if (baseQuery.Problem is not null)
            {
                Report(SqlDiagnostics.BaseNotSingleSelect, new[] { method.QueryName, baseQuery.Problem });
                baseProblem = true;
            }
            else if (baseQuery.Clauses.Count > 0)
            {
                Report(SqlDiagnostics.BaseTopLevelClause, new[] { method.QueryName, string.Join(", ", baseQuery.Clauses) });
                baseProblem = bind.Shape != ResultShape.Known;
            }
        }

        var parameterCode = new List<string>();
        var registryParameters = new List<RegistryParameter>();
        var creators = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (bind.ParseError is null)
        {
            BindParameters(method, bind, Report, parameterCode, registryParameters, creators);
        }

        var columns = new List<string>();
        var registryColumns = new List<RegistryColumn>();
        var sourceColumns = new List<SourceColumn>();
        string? reader = null;
        var mode = method.ReturnKind;
        if (bind.ParseError is null && !baseProblem && mode is not ReturnKind.Execute and not ReturnKind.None)
        {
            reader = BuildReader(method, bind, Report, columns, registryColumns, ref mode, sourceColumns);
        }

        if (source)
        {
            return diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error) || bind.Base is null
                ? Stub(method, GeneratedCode)
                : RenderSource(method, bind.Base, registryParameters, registryColumns, sourceColumns, creators);
        }

        if (method.NullableResultRequired)
        {
            Report(SqlDiagnostics.NullableResultRequired, new[] { method.QueryName, (method.ElementType ?? "T").TrimEnd('?') });
        }

        return Render(method, diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error), bind.RewrittenSql ?? method.Sql, parameterCode, registryParameters, columns, registryColumns, reader, mode, byName: bind.Shape != ResultShape.Known);
    }

    /// <summary>
    /// The parameters' code (<c>__command.Parameters.Add(…)</c>) and registry entries; <paramref name="creators"/> gets each
    /// parameter's creation expression by method parameter name, what a SqlSource's base parameters are made of.
    /// </summary>
    private static void BindParameters(MethodModel method, BoundSql bind, Action<DiagnosticDescriptor, string[]> report, List<string> code, List<RegistryParameter> registry, Dictionary<string, string> creators)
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
            if (parameter.Json is { } json && !parameter.IsTableType)
            {
                // 1.4.0 S5: a list without a table type, sent as one JSON array.
                if (JsonParameter(method, bind, sqlName, parameter, json, report) is { } jsonCall)
                {
                    creators[parameter.Name] = jsonCall;
                    code.Add($"__command.Parameters.Add({jsonCall});");
                    registry.Add(new RegistryParameter(sqlName, "nvarchar(max)", false, true));
                }

                continue;
            }

            if (bind.IsTableParameter(sqlName) || parameter.IsTableType || parameter.Kind is ClrKind.TableOfInt32 or ClrKind.TableOfInt64 or ClrKind.TableOfGuid or ClrKind.TableOfRecords)
            {
                if (!parameter.IsTableType || parameter.SqlParamStoreType is null)
                {
                    report(SqlDiagnostics.ParameterTypeUnresolved, new[] { method.QueryName, parameter.Name });
                    continue;
                }

                var escapedType = Escape(parameter.SqlParamStoreType);
                var tvpCall = parameter.Kind switch
                {
                    ClrKind.TableOfInt32 => $"global::OpenAutoMapper.Sql.SqlServer.SqlServerParameters.StructuredInts(\"{sqlName}\", \"{escapedType}\", {valueName})",
                    ClrKind.TableOfInt64 => $"global::OpenAutoMapper.Sql.SqlServer.SqlServerParameters.StructuredBigInts(\"{sqlName}\", \"{escapedType}\", {valueName})",
                    ClrKind.TableOfGuid => $"global::OpenAutoMapper.Sql.SqlServer.SqlServerParameters.StructuredGuids(\"{sqlName}\", \"{escapedType}\", {valueName})",
                    ClrKind.TableOfRecords => $"global::OpenAutoMapper.Sql.SqlServer.SqlServerParameters.Structured(\"{sqlName}\", \"{escapedType}\", {valueName})",
                    _ => null,
                };
                if (tvpCall is null)
                {
                    report(SqlDiagnostics.UnsupportedParameterType, new[] { method.QueryName, parameter.Name, "table-valued parameters take IEnumerable<int>, IEnumerable<long>, IEnumerable<Guid> or IEnumerable<SqlDataRecord>" });
                    continue;
                }

                creators[parameter.Name] = tvpCall;
                code.Add($"__command.Parameters.Add({tvpCall});");
                registry.Add(new RegistryParameter(sqlName, parameter.SqlParamStoreType, true, true));
                continue;
            }

            if (parameter.SqlParamStoreType is null && bind.TryGetConflict(sqlName, out var conflicting))
            {
                report(SqlDiagnostics.ConflictingParameterTypes, new[] { method.QueryName, parameter.Name, conflicting });
                continue;
            }

            if (parameter.SqlParamStoreType is null && method.ReturnKind == ReturnKind.Source && !bind.TryGetBinding(sqlName, out _)
                && bind.TryGetDerivedConflict(sqlName, out var derivedConflict))
            {
                report(SqlDiagnostics.ConflictingParameterTypes, new[] { method.QueryName, parameter.Name, derivedConflict });
                continue;
            }

            var storeText = parameter.SqlParamStoreType ?? (bind.TryGetBinding(sqlName, out var bound) ? bound : null)
                ?? (method.ReturnKind == ReturnKind.Source && bind.TryGetDerivedBinding(sqlName, out var derived) ? derived : null);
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

            creators[parameter.Name] = $"new {SqlParameter}(\"{sqlName}\", {SqlDbType}.{store.SqlDbType}) {{ {settings}Value = {value} }}";
            code.Add($"__command.Parameters.Add({creators[parameter.Name]});");
            registry.Add(new RegistryParameter(sqlName, storeText, false, parameter.SqlParamStoreType is not null));
        }
    }

    /// <summary>
    /// A list parameter without a table type (1.4.0 S5): checks that the SQL reads it through OPENJSON(@p) WITH (…) only,
    /// each WITH column with a path its items have (paths are case-sensitive: a wrong one reads NULL) and a type that
    /// holds their values and is the type of the column it meets; returns the parameter's creation, or null after
    /// reporting.
    /// </summary>
    private static string? JsonParameter(MethodModel method, BoundSql bind, string sqlName, ParameterModel parameter, JsonListModel json, Action<DiagnosticDescriptor, string[]> report)
    {
        void Fail(string reason) => report(SqlDiagnostics.CollectionNotReadAsJson, new[] { method.QueryName, parameter.Name, reason });
        if (json.Problem is { } problem)
        {
            report(SqlDiagnostics.UnsupportedParameterType, new[] { method.QueryName, parameter.Name, problem });
            return null;
        }

        var uses = bind.JsonUsesOf(sqlName).ToList();
        if (bind.IsTableParameter(sqlName))
        {
            Fail($"is read as a table: a list without a table type is sent as one JSON array, which the SQL reads with OPENJSON({sqlName}) WITH (…); for a table-valued parameter add [SqlParam(\"<table type>\", IsTableType = true)]");
            return null;
        }

        if (uses.Count == 0 || bind.UsedOutsideOpenJson(sqlName))
        {
            Fail($"is sent as one JSON array, so the SQL must read it with OPENJSON({sqlName}) WITH (…) and use it nowhere else");
            return null;
        }

        if (uses.Any(u => !u.HasWith))
        {
            Fail($"is read by OPENJSON({sqlName}) without a WITH clause, which returns the JSON's text; declare its columns and their types with WITH (…)");
            return null;
        }

        if (uses.Any(u => u.RowPattern is { } pattern && JsonPath(new JsonColumn("", null, pattern, false)) != "$"))
        {
            Fail($"is read by OPENJSON({sqlName}, <path>), but the list is one array at '$': drop the path");
            return null;
        }

        if (parameter.SqlParamStoreType is not null)
        {
            Fail("has [SqlParam(…)] without IsTableType, which doesn't apply to a list sent as JSON; remove it, or add IsTableType = true for a table-valued parameter");
            return null;
        }

        var ok = true;
        var milliseconds = new HashSet<string>(StringComparer.Ordinal);
        var precise = new HashSet<string>(StringComparer.Ordinal);
        var read = new HashSet<string>(StringComparer.Ordinal);
        var row = json.ElementTypeName.Replace("global::", "");
        foreach (var use in uses)
        {
            if (!json.IsRows && (use.Columns.Count != 1 || JsonPath(use.Columns[0]) != "$"))
            {
                Fail($"is a list of values, which OPENJSON({sqlName}) WITH (…) reads as one column whose path is '$'");
                ok = false;
                continue;
            }

            foreach (var column in use.Columns)
            {
                var path = JsonPath(column);
                MemberModel? member = null;
                if (json.IsRows)
                {
                    var key = path.StartsWith("$.", StringComparison.Ordinal) ? Unquote(path.Substring(2)) : null;
                    member = key is null ? null : json.Members.FirstOrDefault(m => string.Equals(m.Name, key, StringComparison.Ordinal));
                    if (member is null)
                    {
                        Fail($"is a list of {row}, which has no member that path '{path}' of WITH column '{column.Name}' names (paths are case-sensitive: '$.<Member>')");
                        ok = false;
                        continue;
                    }
                }

                if (column.AsJson)
                {
                    Fail($"has WITH column '{column.Name}' read AS JSON; read the value");
                    ok = false;
                    continue;
                }

                var kind = member?.Kind ?? json.ScalarKind;
                var typeName = (member?.TypeName ?? json.ElementTypeName).Replace("global::", "");
                read.Add(member?.Name ?? "");
                if (column.Type is null || !StoreType.TryParse(column.Type, out var store) || !store.Fits(kind))
                {
                    Fail($"has {(member is null ? "values" : $"member '{member.Name}'")} of type {typeName}, which WITH column '{column.Name}' {column.Type ?? "(no type)"} doesn't hold");
                    ok = false;
                    continue;
                }

                // OPENJSON cuts a string to its WITH length without an error, wherever the column then goes (a CTE, an
                // expression, LIKE, the result), so a list's string column is as long as its kind gets.
                if (IsString(store) && !(store.Name == "varchar" && store.Size is 8000 or -1 || store.Name == "nvarchar" && store.Size is 4000 or -1))
                {
                    Fail($"has WITH column '{column.Name}' of type {column.Type}: OPENJSON cuts a longer value to fit without an error, so declare it varchar(8000) or nvarchar(4000) (max for a longer column)");
                    ok = false;
                    continue;
                }

                if (kind == ClrKind.DateTime)
                {
                    (store.Name is "datetime" or "smalldatetime" ? milliseconds : precise).Add(member?.Name ?? "");
                    if (milliseconds.Contains(member?.Name ?? "") && precise.Contains(member?.Name ?? ""))
                    {
                        Fail($"has {(member is null ? "values" : $"member '{member.Name}'")} read as datetime or smalldatetime (to the millisecond) and as another date type; its JSON value has one precision");
                        ok = false;
                    }
                }

                foreach (var meet in bind.JsonMeetsOf(sqlName).Where(m => m.Use == use.Index && string.Equals(m.Column, column.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    if (!StoreType.TryParse(meet.StoreType, out var met))
                    {
                        continue;
                    }

                    if (!met.Fits(kind))
                    {
                        Fail($"has {(member is null ? "values" : $"member '{member.Name}'")} of type {typeName}, which meet a {meet.StoreType} column (WITH column '{column.Name}'); give {(member is null ? "the list" : "the member")} a type that column holds");
                        ok = false;
                    }
                    else if (MeetSuggestion(store, met, meet.StoreType) is { } suggestion)
                    {
                        report(SqlDiagnostics.JsonColumnTypeMismatch, new[]
                        {
                            method.QueryName, sqlName, column.Name, column.Type, meet.StoreType, suggestion,
                            IsString(met) ? ", longer than the column's, so a longer value fails or doesn't match instead of being cut to fit" : "",
                        });
                        ok = false;
                    }
                }
            }
        }

        foreach (var member in json.Members.Where(m => !read.Contains(m.Name)))
        {
            Fail($"has member '{row}.{member.Name}' that no OPENJSON({sqlName}) WITH column reads; read it or mark it [SqlIgnore]");
            ok = false;
        }

        if (!ok)
        {
            return null;
        }

        var writer = EmitText.JsonItemWriter(json, parameter.Name, m => m.Name, m => milliseconds.Contains(m?.Name ?? ""));
        return $"global::OpenAutoMapper.Sql.SqlServer.SqlServerParameters.Json(\"{sqlName}\", global::OpenAutoMapper.Sql.SqlJson.Array({Identifier(parameter.Name)}{(parameter.IsNullable ? "!" : "")}, {writer}, \"{parameter.Name}\"))";
    }

    /// <summary>
    /// Whether <paramref name="text"/> is the type <paramref name="type"/> is, defaults and synonyms included (numeric is
    /// decimal, rowversion is timestamp: one SqlDbType).
    /// </summary>
    private static bool SameStoreType(string text, StoreType type) =>
        StoreType.TryParse(text, out var other) && other.SqlDbType == type.SqlDbType && other.Size == type.Size && other.Precision == type.Precision && other.Scale == type.Scale;

    private static bool IsString(StoreType type) => type.Name is "char" or "varchar" or "nchar" or "nvarchar";

    /// <summary>
    /// The WITH type to declare when <paramref name="with"/> doesn't suit the column it meets, or null when it does. A
    /// string column takes a longer string of its own kind (varchar for char and varchar, nvarchar for nchar and
    /// nvarchar): OPENJSON cuts a value to its WITH length without an error, so an equal length would match or insert a
    /// longer value cut to fit. Any other column takes its own type, precision and scale (a narrower decimal rounds).
    /// </summary>
    private static string? MeetSuggestion(StoreType with, StoreType met, string metText)
    {
        if (IsString(met))
        {
            var family = met.Name is "nchar" or "nvarchar" ? "nvarchar" : "varchar";
            var longer = with.Name == family && (with.Size == -1 || met.Size != -1 && with.Size > met.Size);
            return longer ? null
                : met.Size == -1 || met.Size >= (family == "varchar" ? 8000 : 4000) ? family + "(max)"
                : family == "varchar" ? "varchar(8000)" : "nvarchar(4000)";
        }

        return with.Name == met.Name && with.Size == met.Size && with.Precision == met.Precision && with.Scale == met.Scale ? null : metText;
    }

    /// <summary>A WITH column's path without its lax/strict mode; none is '$.&lt;column name&gt;'.</summary>
    private static string JsonPath(JsonColumn column)
    {
        var path = (column.Path ?? "$." + column.Name).Trim();
        foreach (var mode in new[] { "lax ", "strict " })
        {
            if (path.StartsWith(mode, StringComparison.OrdinalIgnoreCase))
            {
                path = path.Substring(mode.Length).TrimStart();
            }
        }

        return path;
    }

    private static string Unquote(string key) =>
        key.Length >= 2 && key[0] == '"' && key[key.Length - 1] == '"' ? key.Substring(1, key.Length - 2) : key;

    private static string? BuildReader(MethodModel method, BoundSql bind, Action<DiagnosticDescriptor, string[]> report, List<string> columns, List<RegistryColumn> registry, ref ReturnKind mode, List<SourceColumn> sourceColumns)
    {
        var usesOrdinals = false;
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
            string? scalarStoreType = null;
            if (bind.Shape == ResultShape.Known)
            {
                if (bind.Columns.Count != 1)
                {
                    report(SqlDiagnostics.InvalidMethod, new[] { method.QueryName, $"a scalar result needs exactly one result column, the SQL returns {bind.Columns.Count}" });
                    return null;
                }

                scalarStoreType = bind.Columns[0].StoreType;
                CheckColumn(method, bind.Columns[0], element.ScalarKind, element.TypeName, element.ScalarNullable, true, null, "result", report);
                registry.Add(new RegistryColumn(bind.Columns[0].Name, scalarStoreType ?? "", Target(element.ScalarKind, element.ScalarNullable), Nullability(bind.Columns[0].Nullable)));
            }
            else
            {
                registry.Add(new RegistryColumn("", "", Target(element.ScalarKind, element.ScalarNullable), ""));
            }

            // Scalars read column 0 directly without resolving column names or allocating an ordinal array.
            return $"static __reader => {Read(element.ScalarKind, element.TypeName, element.ScalarNullable, "0", scalarStoreType, defaultOnNull: mode == ReturnKind.Scalar)}";
        }

        var members = element.Members.Items;
        var bindableMembers = members.Where(m => !m.IsIgnored).ToList();
        foreach (var navigation in members.Where(m => m.IgnoredAsNavigation))
        {
            report(SqlDiagnostics.NavigationIgnored, new[] { method.QueryName, navigation.Name, element.TypeName.Replace("global::", "") });
        }

        List<(MemberModel Member, int Ordinal, string? StoreType)> bindings = new();
        if (bind.Shape == ResultShape.Known)
        {
            var ambiguous = new HashSet<string>(StringComparer.Ordinal);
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

                // A column meets an explicitly mapped [SqlColumnName]/[Column] member first, else the member of its name
                // ignoring case, else the one member whose name matches it ignoring underscores too (created_at -> CreatedAt).
                var member = bindableMembers.FirstOrDefault(m => m.ColumnName is { } cn && string.Equals(cn, column.Name, StringComparison.OrdinalIgnoreCase))
                    ?? bindableMembers.FirstOrDefault(m => m.ColumnName is null && string.Equals(m.Name, column.Name, StringComparison.OrdinalIgnoreCase));
                if (member is null)
                {
                    var candidates = bindableMembers.Where(m => m.ColumnName is null && SqlColumnNames.Match(column.Name, m.Name)).ToList();
                    if (candidates.Count > 1)
                    {
                        ambiguous.UnionWith(candidates.Select(m => m.Name));
                        report(SqlDiagnostics.InvalidMethod, new[] { method.QueryName, $"result column '{column.Name}' matches members {string.Join(" and ", candidates.Select(m => m.Name))} of '{element.TypeName}' ignoring underscores; alias it to one of them" });
                        continue;
                    }

                    member = candidates.FirstOrDefault();
                }

                if (member is null)
                {
                    // A column selected into a member left out as a navigation: its type doesn't fit (OMSQL012, as without
                    // the opt-in), not "no member".
                    if (members.FirstOrDefault(m => m.IgnoredAsNavigation && MatchesColumn(m, column.Name)) is { } navigation)
                    {
                        CheckColumn(method, column, navigation.Kind, navigation.TypeName, navigation.IsNullable, navigation.NullableKnown, null, navigation.Name, report);
                        continue;
                    }

                    report(SqlDiagnostics.ColumnWithoutMember, new[] { method.QueryName, column.Name, element.TypeName });
                    continue;
                }

                // Two columns that meet one member (item_id and ItemId) would both fill it.
                if (bindings.Any(b => ReferenceEquals(b.Member, member)))
                {
                    report(SqlDiagnostics.DuplicateResultColumn, new[] { method.QueryName, column.Name });
                    continue;
                }

                CheckColumn(method, column, member.Kind, member.TypeName, member.IsNullable, member.NullableKnown, null, member.Name, report);
                if (method.ReturnKind == ReturnKind.Source)
                {
                    // 1.4.0 S6: a SqlSource's column type also through derived tables and agreeing UNION branches, else the
                    // member's [SqlStoreType]; a string or date member still untyped is OMSQL028 (its filters would send
                    // nvarchar(4000) or datetime2).
                    // A CAST's type without a length has 30 (derived types carry it already); a table column's is as written.
                    var known = column.StoreType is { } direct ? (column.FromCast ? SqlBinder.WithCastLength(direct) : direct) : column.DerivedStoreType;
                    var given = member.StoreType;
                    if (given is not null)
                    {
                        if (!StoreType.TryParse(given, out var givenType))
                        {
                            report(SqlDiagnostics.UnknownStoreType, new[] { method.QueryName, given });
                            given = null;
                        }
                        else if (!givenType.Fits(member.Kind))
                        {
                            report(SqlDiagnostics.TypeMismatch, new[] { method.QueryName, column.Name, given, member.Name, member.TypeName });
                            given = null;
                        }
                        else if (known is not null && !SameStoreType(known, givenType))
                        {
                            report(SqlDiagnostics.StoreTypeSetAside, new[] { method.QueryName, member.Name, element.TypeName.Replace("global::", ""), given, known });
                        }
                    }

                    var storeType = known ?? given;

                    // A string member sends nvarchar(4000) and a DateTime datetime2 without a type; DateOnly (date) and
                    // DateTimeOffset (datetimeoffset) send their own.
                    if (storeType is null && member.Kind is ClrKind.String or ClrKind.DateTime)
                    {
                        report(SqlDiagnostics.UntypedSourceMember, new[] { method.QueryName, member.Name, element.TypeName.Replace("global::", ""), member.Kind == ClrKind.String ? "nvarchar(4000)" : "datetime2" });
                    }

                    sourceColumns.Add(new SourceColumn(member.Name, column.Name, storeType ?? "", (column.Nullable ?? column.DerivedNullable) != false));
                }
                else
                {
                    sourceColumns.Add(new SourceColumn(member.Name, column.Name, column.StoreType ?? "", column.Nullable != false));
                }
                bindings.Add((member, columns.Count, column.StoreType));
                columns.Add(column.Name);
                registry.Add(new RegistryColumn(column.Name, column.StoreType ?? "", Target(member.Kind, member.IsNullable), Nullability(column.Nullable)));
            }

            // With '*' or an unnamed expression the full column list isn't known; those are reported already.
            var complete = !bind.HasStar && bind.Columns.All(c => c.UnnamedExpression is null);
            foreach (var member in complete ? bindableMembers : Enumerable.Empty<MemberModel>())
            {
                // Bound, or named by a column (the rule before underscores counted, kept so nothing that built changes), or
                // already reported as ambiguous. A column that only matches it ignoring underscores but filled another
                // member doesn't count: the member would keep its default without a word.
                var covered = bindings.Any(b => ReferenceEquals(b.Member, member))
                    || bind.Columns.Any(c => string.Equals(c.Name, member.Name, StringComparison.OrdinalIgnoreCase))
                    || ambiguous.Contains(member.Name);
                if (!covered)
                {
                    report(SqlDiagnostics.MemberWithoutColumn, MemberWithoutColumnArguments(method, element, member));
                }
            }
        }
        else
        {
            // Procedure and [SqlReader] results aren't known at build time: map members by name, checked at runtime
            // (missing columns throw ShapeMismatchException) and by the schema check in tests.
            usesOrdinals = true;
            foreach (var member in bindableMembers)
            {
                if (member.Kind == ClrKind.Unsupported)
                {
                    report(SqlDiagnostics.TypeMismatch, new[] { method.QueryName, member.Name, "?", member.Name, member.TypeName });
                    continue;
                }

                var expectedName = member.ColumnName ?? member.Name;
                bindings.Add((member, columns.Count, null));
                columns.Add(expectedName);
                registry.Add(new RegistryColumn(expectedName, "", Target(member.Kind, member.IsNullable), ""));
            }
        }

        if (method.ReturnKind == ReturnKind.Source)
        {
            return null;   // OData writes a source's rows as JSON; T is never constructed (ADR 0004 D8).
        }

        string OrdinalExpr(int ordinal) => usesOrdinals ? $"__o[{ordinal}]" : ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Construct(element, members, usesOrdinals, bindings.Select(b => (b.Member, Read(b.Member.Kind, b.Member.TypeName, b.Member.IsNullable, OrdinalExpr(b.Ordinal), b.StoreType))).ToList());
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

    private static string Read(ClrKind kind, string typeName, bool nullable, string ordinal, string? storeType = null, bool defaultOnNull = false)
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
            ClrKind.Enum => ReadEnum(typeName, ordinal, storeType),
            _ => "default!",
        };

        return nullable ? $"__reader.IsDBNull({ordinal}) ? null : {read}"
            : defaultOnNull ? $"__reader.IsDBNull({ordinal}) ? default : {read}"
            : read;
    }

    private static string ReadEnum(string typeName, string ordinal, string? storeType)
    {
        if (storeType is not null && StoreType.TryParse(storeType, out var parsed))
        {
            return parsed.Name switch
            {
                "tinyint" => $"({typeName})__reader.GetByte({ordinal})",
                "smallint" => $"({typeName})__reader.GetInt16({ordinal})",
                "int" => $"({typeName})__reader.GetInt32({ordinal})",
                "bigint" => $"({typeName})__reader.GetInt64({ordinal})",
                _ => $"({typeName})global::System.Convert.ToInt64(__reader.GetValue({ordinal}), global::System.Globalization.CultureInfo.InvariantCulture)",
            };
        }

        return $"({typeName})global::System.Convert.ToInt64(__reader.GetValue({ordinal}), global::System.Globalization.CultureInfo.InvariantCulture)";
    }

    /// <summary>A SqlSource&lt;T&gt; (ADR 0004 D3): the SQL cut at its parameters, numbered by first appearance.</summary>
    private static string RenderSource(MethodModel method, BaseQuery baseQuery, List<RegistryParameter> registryParameters, List<RegistryColumn> registryColumns, List<SourceColumn> columns, Dictionary<string, string> creators)
    {
        string? Canonical(string variable) => method.Parameters.Items.FirstOrDefault(p => string.Equals("@" + p.Name, variable, StringComparison.OrdinalIgnoreCase))?.Name;
        var references = baseQuery.Variables.Items
            .Select(v => (v.Start, v.Length, Name: Canonical(v.Name)))
            .Where(r => r.Name is not null)
            .Select(r => (r.Start, r.Length, r.Name!))
            .ToList();
        var order = new List<string>();
        var select = Cut(method.Sql, baseQuery.SelectStart, baseQuery.SelectEnd, references, order);
        return EmitText.RenderSource(method, new ProviderEmit(GeneratedCode, "global::Microsoft.Data.SqlClient.SqlCommand", "ScalarAsync<int>", rowCountValueTaskCall: "ScalarValueTaskAsync<int>"), method.Sql, registryParameters, registryColumns,
            "global::OpenAutoMapper.Sql.SqlServer.SqlServerDialect.Instance", select, columns, order.Select(n => (n, creators[n])).ToList());
    }

    private const string GeneratedCode = "[global::System.CodeDom.Compiler.GeneratedCode(\"OpenAutoMapper.Sql.SqlServer.Generator\", \"1.4.1\")]";

    private static string Render(MethodModel method, bool stub, string sql, List<string> parameters, List<RegistryParameter> registryParameters, List<string> columns, List<RegistryColumn> registryColumns, string? reader, ReturnKind mode, bool byName = false)
    {
        if (stub)
        {
            return Stub(method, GeneratedCode);
        }

        var commandSql = mode == ReturnKind.RowCount ? sql + "\nSELECT @@ROWCOUNT;" : sql;
        return RenderMethod(method, new ProviderEmit(GeneratedCode, "global::Microsoft.Data.SqlClient.SqlCommand", "ScalarAsync<int>", rowCountValueTaskCall: "ScalarValueTaskAsync<int>"), sql, commandSql, parameters, registryParameters, columns, registryColumns, reader, mode, byName);
    }
}
