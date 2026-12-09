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

            // The hoisted CTEs are renamed (CteRenames), with the references spelled exactly as they are. A table name
            // without a schema that SQL Server might still bind to a CTE under the database's collation, a CTE or table
            // name that starts with '#' (SQL Server binds tempdb..#x to a CTE named #x), two CTEs equal ignoring case, or
            // a name the prefix would push past 128 characters fails the build instead.
            foreach (var reference in baseQuery.UnqualifiedReferences.Items)
            {
                Report(SqlDiagnostics.CteUnqualifiedReference, new[] { method.QueryName, reference });
            }

            foreach (var name in baseQuery.HashNames.Items)
            {
                Report(SqlDiagnostics.CteHashName, new[] { method.QueryName, name.Name, name.Text });
            }

            foreach (var pair in baseQuery.SameNameCtes.Items)
            {
                Report(SqlDiagnostics.CteSameName, new[] { method.QueryName, pair.Name, pair.Text });
            }

            foreach (var name in baseQuery.CteNames.Items.Select(n => n.Name).Distinct(StringComparer.Ordinal).Where(n => CtePrefixLength + n.Length > MaxNameLength))
            {
                Report(SqlDiagnostics.CteNameTooLong, new[] { method.QueryName, name, CtePrefixLength.ToString(System.Globalization.CultureInfo.InvariantCulture), (MaxNameLength - CtePrefixLength).ToString(System.Globalization.CultureInfo.InvariantCulture) });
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
            return diagnostics.Count > 0 || bind.Base is null
                ? Stub(method, GeneratedCode)
                : RenderSource(method, bind.Base, registryParameters, registryColumns, sourceColumns, creators);
        }

        if (method.NullableResultRequired)
        {
            Report(SqlDiagnostics.NullableResultRequired, new[] { method.QueryName, (method.ElementType ?? "T").TrimEnd('?') });
        }

        return Render(method, diagnostics.Count > 0, bind.RewrittenSql ?? method.Sql, parameterCode, registryParameters, columns, registryColumns, reader, mode);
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

            creators[parameter.Name] = $"new {SqlParameter}(\"{sqlName}\", {SqlDbType}.{store.SqlDbType}) {{ {settings}Value = {value} }}";
            code.Add($"__command.Parameters.Add({creators[parameter.Name]});");
            registry.Add(new RegistryParameter(sqlName, storeText, false, parameter.SqlParamStoreType is not null));
        }
    }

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

                // A column meets the member of its name ignoring case, else the one member whose name matches it ignoring
                // underscores too (created_at reads into CreatedAt), as the PostgreSQL generator, the runtime and
                // oam sql verify match them (SqlColumnNames).
                var member = bindableMembers.FirstOrDefault(m => string.Equals(m.Name, column.Name, StringComparison.OrdinalIgnoreCase));
                if (member is null)
                {
                    var candidates = bindableMembers.Where(m => SqlColumnNames.Match(column.Name, m.Name)).ToList();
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
                sourceColumns.Add(new SourceColumn(member.Name, column.Name, column.StoreType ?? "", column.Nullable != false));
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

                bindings.Add((member, columns.Count, null));
                columns.Add(member.Name);
                registry.Add(new RegistryColumn(member.Name, "", Target(member.Kind, member.IsNullable), ""));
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

    /// <summary>
    /// A SqlSource&lt;T&gt; (ADR 0004 D3): the SQL cut at its parameters, a WITH hoisted into its own template (SQL Server can't
    /// nest a CTE in a derived table). Both templates number the parameters by first appearance, and share it.
    /// </summary>
    private static string RenderSource(MethodModel method, BaseQuery baseQuery, List<RegistryParameter> registryParameters, List<RegistryColumn> registryColumns, List<SourceColumn> columns, Dictionary<string, string> creators)
    {
        string? Canonical(string variable) => method.Parameters.Items.FirstOrDefault(p => string.Equals("@" + p.Name, variable, StringComparison.OrdinalIgnoreCase))?.Name;
        var references = baseQuery.Variables.Items
            .Select(v => (v.Start, v.Length, Name: Canonical(v.Name)))
            .Where(r => r.Name is not null)
            .Select(r => (r.Start, r.Length, r.Name!))
            .ToList();
        var order = new List<string>();
        var renames = CteRenames(method, baseQuery);
        var with = baseQuery.WithStart < 0 ? null : Cut(method.Sql, baseQuery.WithStart, baseQuery.WithEnd, references, order, renames);
        var select = Cut(method.Sql, baseQuery.SelectStart, baseQuery.SelectEnd, references, order, renames);
        return EmitText.RenderSource(method, new ProviderEmit(GeneratedCode, "global::Microsoft.Data.SqlClient.SqlCommand", "ScalarAsync<int>"), method.Sql, registryParameters, registryColumns,
            "global::OpenAutoMapper.Sql.SqlServer.SqlServerDialect.Instance", select, with, columns, order.Select(n => (n, creators[n])).ToList());
    }

    /// <summary>"oa" + 8 hex digits + "_": the prefix of a base query's CTEs.</summary>
    private const int CtePrefixLength = 11;

    /// <summary>SQL Server's longest name (sysname).</summary>
    private const int MaxNameLength = 128;

    /// <summary>
    /// The new names of a base query's CTEs: a prefix of its own (from the method's name and signature) on each, so the
    /// hoisted WITH lists of several bases compose into one statement without a clash, and no CTE shadows a table that
    /// another base names without a schema. Every occurrence of a CTE gets the same new name, from its definition without
    /// trailing spaces (a reference is spelled exactly as the CTE, trailing spaces aside; OMSQL026 refuses any other). An
    /// unaliased reference keeps its old name as the alias, for the column qualifiers. A name the prefix would push past
    /// 128 characters is OMSQL027, so no source is generated for it.
    /// </summary>
    private static List<(int Start, int Length, string Text)> CteRenames(MethodModel method, BaseQuery baseQuery)
    {
        var prefix = "oa" + Fnv(method.QueryName + "\n" + method.Signature).ToString("x8", System.Globalization.CultureInfo.InvariantCulture) + "_";
        var renames = new List<(int, int, string)>();
        foreach (var n in baseQuery.CteNames.Items)
        {
            var name = prefix + n.Name;
            var text = n.Quote switch
            {
                '"' => "\"" + name.Replace("\"", "\"\"") + "\"",
                '\0' when IsRegularIdentifier(name) => name,
                _ => "[" + name.Replace("]", "]]") + "]",
            };
            renames.Add((n.Start, n.Length, n.KeepAsAlias ? text + " AS " + method.Sql.Substring(n.Start, n.Length) : text));
        }

        return renames;
    }

    /// <summary>Whether a name can be written without quotes: letters, digits, '_', '@', '#' and '$', starting with a letter.</summary>
    private static bool IsRegularIdentifier(string name) =>
        name.Length > 0 && char.IsLetter(name[0]) && name.All(c => char.IsLetterOrDigit(c) || c is '_' or '@' or '#' or '$');

    private static uint Fnv(string text)
    {
        unchecked
        {
            var hash = 2166136261u;
            foreach (var c in text)
            {
                hash = (hash ^ c) * 16777619u;
            }

            return hash;
        }
    }

    private const string GeneratedCode = "[global::System.CodeDom.Compiler.GeneratedCode(\"OpenAutoMapper.Sql.SqlServer.Generator\", \"1.1.0\")]";

    private static string Render(MethodModel method, bool stub, string sql, List<string> parameters, List<RegistryParameter> registryParameters, List<string> columns, List<RegistryColumn> registryColumns, string? reader, ReturnKind mode)
    {
        if (stub)
        {
            return Stub(method, GeneratedCode);
        }

        var commandSql = mode == ReturnKind.RowCount ? sql + "\nSELECT @@ROWCOUNT;" : sql;
        return RenderMethod(method, new ProviderEmit(GeneratedCode, "global::Microsoft.Data.SqlClient.SqlCommand", "ScalarAsync<int>"), sql, commandSql, parameters, registryParameters, columns, registryColumns, reader, mode);
    }
}
