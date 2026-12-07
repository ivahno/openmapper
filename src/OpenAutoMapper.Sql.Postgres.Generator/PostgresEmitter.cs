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
            return hasErrors() ? Stub(method) : Render(method, method.Sql, method.Sql, new List<string>(), new List<RegistryParameter>(), readerColumns, new List<RegistryColumn>(), reader, readerMode, "");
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
        var commandSql = BindParameters(method, statements, report, parameterCode, registryParameters);

        var key = DescriptionKey(method.Sql, registryParameters.Select(p => p.Name + ":" + p.Type));
        var described = descriptions.Items.FirstOrDefault(d => d.Key == key);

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
            report(SqlDiagnostics.NotDescribed, new[] { method.QueryName, descriptions.Count == 0 ? "has no description" : "changed since it was described" });
        }

        return Render(method, method.Sql, commandSql, parameterCode, registryParameters, columns, registryColumns, readerCode, mode, key);
    }

    /// <summary>
    /// The parameters' code and registry entries; returns the SQL the command sends. A single statement is sent with
    /// positional placeholders ($1, unnamed parameters), rewritten here once instead of by Npgsql on every execution;
    /// several statements keep their names (Npgsql splits them).
    /// </summary>
    private static string BindParameters(MethodModel method, List<PgSqlText.Statement> statements, Action<DiagnosticDescriptor, string[]> report, List<string> code, List<RegistryParameter> registry)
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

        string Add(string clrType, string settings, string value) =>
            $"__command.Parameters.Add(new global::Npgsql.NpgsqlParameter<{clrType}> {{ {settings}TypedValue = {value} }});";

        if (statements.Count == 1)
        {
            var (positional, order) = PgSqlText.ToPositional(method.Sql, statements[0], created.Keys);
            foreach (var name in order)
            {
                var (clrType, settings, value) = created[name];
                code.Add(Add(clrType, settings, value));
            }

            return positional;
        }

        foreach (var parameter in method.Parameters.Items.Where(p => created.ContainsKey(p.Name)))
        {
            var (clrType, settings, value) = created[parameter.Name];
            code.Add(Add(clrType, "ParameterName = " + Literal(parameter.Name) + ", " + settings, value));
        }

        return method.Sql;
    }

    private static string? BuildReader(MethodModel method, DescriptionModel? described, bool? returnsRows, Action<DiagnosticDescriptor, string[]> report, List<string> columns, List<RegistryColumn> registry, ref ReturnKind mode)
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

                var member = bindable.FirstOrDefault(m => SqlColumnNames.Match(m.Name, column.Name));
                if (member is null)
                {
                    report(SqlDiagnostics.ColumnWithoutMember, new[] { method.QueryName, column.Name, element.TypeName });
                    continue;
                }

                CheckColumn(method, column, member.Kind, member.ElementKind, member.TypeName, member.IsNullable, member.NullableKnown, member.Name, report);
                bindings.Add((member, columns.Count, column.Type, column.Nullable));
                columns.Add(column.Name);
                registry.Add(new RegistryColumn(column.Name, column.Type, Target(member.Kind, member.IsNullable), Nullability(column.Nullable)));
            }

            foreach (var member in bindable)
            {
                if (!described.Columns.Any(c => SqlColumnNames.Match(c.Name, member.Name)))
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
                if (member.Kind == ClrKind.Unsupported)
                {
                    report(SqlDiagnostics.TypeMismatch, new[] { method.QueryName, member.Name, "?", member.Name, member.TypeName });
                    continue;
                }

                bindings.Add((member, columns.Count, null, null));
                columns.Add(member.Name);
                registry.Add(new RegistryColumn(member.Name, "", Target(member.Kind, member.IsNullable), ""));
            }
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

    private const string GeneratedCode = "[global::System.CodeDom.Compiler.GeneratedCode(\"OpenAutoMapper.Sql.Postgres.Generator\", \"1.2.0\")]";

    private static string Stub(MethodModel method) => EmitText.Stub(method, GeneratedCode);

    private static string Render(MethodModel method, string sql, string commandSql, List<string> parameters, List<RegistryParameter> registryParameters, List<string> columns, List<RegistryColumn> registryColumns, string? reader, ReturnKind mode, string key) =>
        RenderMethod(method, new ProviderEmit(GeneratedCode, "global::Npgsql.NpgsqlCommand", "ExecuteNonQueryAsync", $", Provider = \"postgres\", DescriptionKey = \"{key}\""), sql, commandSql, parameters, registryParameters, columns, registryColumns, reader, mode);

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
