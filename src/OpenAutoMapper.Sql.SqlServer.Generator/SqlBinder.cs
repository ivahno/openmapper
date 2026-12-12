using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.SqlServer.TransactSql.ScriptDom;

using OpenAutoMapper.Sql.Generators;

namespace OpenAutoMapper.Sql.SqlServer.Generator;

internal enum ResultShape
{
    None,
    Known,
    Unknown,
}

/// <summary>
/// A result column: its name (empty for an expression without an alias), its SQL type when known at
/// build time (a table column, a table variable column, a CAST), whether it can be null when known, and
/// the SQL text of an unaliased expression (a scalar result may have one; a row may not).
/// </summary>
/// <param name="DerivedStoreType">
/// The type learned through derived tables and UNION branches that agree (1.4.0 S6), when <paramref name="StoreType"/> is
/// unknown; only SqlSource&lt;T&gt; methods use it, so a row method's code doesn't change.
/// </param>
/// <param name="FromCast">The type is a CAST's or CONVERT's, where a string or binary type without a length has 30.</param>
internal sealed record ResultColumn(string Name, string? StoreType, bool? Nullable, string? UnnamedExpression = null, string? DerivedStoreType = null, bool? DerivedNullable = null, bool FromCast = false);

internal sealed record BoundError(string Id, EquatableArray<string> Arguments);

/// <summary>
/// A column of an <c>OPENJSON(@variable) WITH (…)</c> clause (1.4.0 S5): its declared type, its path as written (null when
/// the WITH column gives none, which reads <c>$.&lt;name&gt;</c>), and whether it is <c>AS JSON</c>.
/// </summary>
internal sealed record JsonColumn(string Name, string? Type, string? Path, bool AsJson);

/// <summary>
/// One <c>OPENJSON(@variable)</c> table source, the <paramref name="Index"/>th in the SQL: <paramref name="HasWith"/> false
/// when it has no WITH clause; <paramref name="RowPattern"/> its second argument ("?" when it isn't a literal).
/// </summary>
internal sealed record JsonUse(string Variable, bool HasWith, EquatableArray<JsonColumn> Columns, string? RowPattern = null, int Index = 0);

/// <summary>A column of the <paramref name="Use"/>th <c>OPENJSON(@variable) WITH</c> compared with or assigned to a table column of <paramref name="StoreType"/>.</summary>
internal sealed record JsonMeet(string Variable, string Column, string StoreType, int Use = 0);

internal sealed record NamedText(string Name, string Text);

/// <summary>A variable reference in the SQL text ("@tenantId" at <see cref="Start"/>, <see cref="Length"/> characters).</summary>
internal sealed record VariableSpan(string Name, int Start, int Length);

/// <summary>
/// What a SqlSource&lt;T&gt; needs of its base query (ADR 0004 D3), recorded for every SQL text and reported only for a
/// source: why it isn't a single SELECT, the clauses at its top level that sort, page or redirect rows, where its query
/// is (offsets), and its variable references.
/// </summary>
internal sealed record BaseQuery(string? Problem, EquatableArray<string> Clauses, int SelectStart, int SelectEnd, EquatableArray<VariableSpan> Variables);

/// <summary>
/// The equatable result of binding one SQL text against the metadata. It is its own incremental step,
/// keyed by the SQL and the metadata only, so moving or editing other methods never re-parses this SQL.
/// </summary>
internal sealed record BoundSql(
    string Sql,
    string? ParseError,
    string? Failure,
    EquatableArray<BoundError> Errors,
    EquatableArray<string> Parameters,
    EquatableArray<NamedText> BindingList,
    EquatableArray<NamedText> ConflictList,
    EquatableArray<string> TableParameters,
    ResultShape Shape,
    EquatableArray<ResultColumn> Columns,
    bool HasStar,
    bool HasDataModification,
    bool RowCountApplies,
    string? RewrittenSql,
    BaseQuery? Base = null,
    EquatableArray<JsonUse> JsonUses = default,
    EquatableArray<JsonMeet> JsonMeets = default,
    EquatableArray<string> OtherVariableUses = default,
    EquatableArray<NamedText> DerivedBindingList = default,
    EquatableArray<NamedText> DerivedConflictList = default)
{
    /// <summary>The types a parameter meets through derived tables, when they differ (SqlSource&lt;T&gt; base queries).</summary>
    public bool TryGetDerivedConflict(string name, out string types) => TryGet(DerivedConflictList, name, out types);

    /// <summary>The type a parameter meets only through a derived table's column (1.4.0 S6; SqlSource&lt;T&gt; base queries).</summary>
    public bool TryGetDerivedBinding(string name, out string type) => TryGet(DerivedBindingList, name, out type);

    /// <summary>The OPENJSON sources reading <paramref name="variable"/>.</summary>
    public IEnumerable<JsonUse> JsonUsesOf(string variable) => JsonUses.Where(u => string.Equals(u.Variable, variable, StringComparison.OrdinalIgnoreCase));

    /// <summary>The table column types each WITH column of OPENJSON(@variable) meets.</summary>
    public IEnumerable<JsonMeet> JsonMeetsOf(string variable) => JsonMeets.Where(m => string.Equals(m.Variable, variable, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether <paramref name="variable"/> appears anywhere but as OPENJSON's first argument.</summary>
    public bool UsedOutsideOpenJson(string variable) => OtherVariableUses.Contains(variable, StringComparer.OrdinalIgnoreCase);

    /// <summary>A [SqlReader]: no SQL; the columns are the members of T, resolved by name at runtime.</summary>
    public static BoundSql Reader { get; } = Failed("", null) with { Shape = ResultShape.Unknown };

    public static BoundSql From(string sql, BindResult r) =>
        new(
            sql,
            r.ParseError,
            null,
            EquatableArray<BoundError>.From(r.Errors.Select(e => new BoundError(e.Descriptor.Id, EquatableArray<string>.From(e.Arguments)))),
            EquatableArray<string>.From(r.Parameters),
            EquatableArray<NamedText>.From(r.Bindings.OrderBy(b => b.Key, StringComparer.OrdinalIgnoreCase).Select(b => new NamedText(b.Key, b.Value))),
            EquatableArray<NamedText>.From(r.Conflicts.OrderBy(c => c.Key, StringComparer.OrdinalIgnoreCase).Select(c => new NamedText(c.Key, string.Join(", ", c.Value)))),
            EquatableArray<string>.From(r.TableParameters.OrderBy(t => t, StringComparer.OrdinalIgnoreCase)),
            r.Shape,
            EquatableArray<ResultColumn>.From(r.Columns),
            r.HasStar,
            r.HasDataModification,
            r.RowCountApplies,
            r.RewrittenSql,
            r.Base,
            EquatableArray<JsonUse>.From(r.JsonUses),
            EquatableArray<JsonMeet>.From(r.JsonMeets.Distinct()),
            EquatableArray<string>.From(r.OtherVariableUses.OrderBy(v => v, StringComparer.OrdinalIgnoreCase)),
            EquatableArray<NamedText>.From(r.DerivedBindings.OrderBy(b => b.Key, StringComparer.OrdinalIgnoreCase).Select(b => new NamedText(b.Key, b.Value))),
            EquatableArray<NamedText>.From(r.DerivedConflicts.OrderBy(c => c.Key, StringComparer.OrdinalIgnoreCase).Select(c => new NamedText(c.Key, string.Join(", ", c.Value)))));

    public static BoundSql Failed(string sql, string? failure) =>
        new(sql, null, failure, EquatableArray<BoundError>.Empty, EquatableArray<string>.Empty, EquatableArray<NamedText>.Empty,
            EquatableArray<NamedText>.Empty, EquatableArray<string>.Empty, ResultShape.None, EquatableArray<ResultColumn>.Empty, false, false, false, null);

    public bool IsTableParameter(string name) => TableParameters.Contains(name, StringComparer.OrdinalIgnoreCase);

    public bool TryGetBinding(string name, out string type) => TryGet(BindingList, name, out type);

    public bool TryGetConflict(string name, out string types) => TryGet(ConflictList, name, out types);

    private static bool TryGet(EquatableArray<NamedText> list, string name, out string text)
    {
        foreach (var item in list)
        {
            if (string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                text = item.Text;
                return true;
            }
        }

        text = "";
        return false;
    }
}

internal sealed class BindError
{
    public BindError(DiagnosticDescriptor descriptor, params string[] arguments)
    {
        Descriptor = descriptor;
        Arguments = arguments;
    }

    public DiagnosticDescriptor Descriptor { get; }

    public string[] Arguments { get; }
}

internal sealed class BindResult
{
    public string? ParseError { get; set; }

    public List<BindError> Errors { get; } = new();

    /// <summary>Parameters in order of first use, as written ("@sku").</summary>
    public List<string> Parameters { get; } = new();

    /// <summary>Store type bound to each parameter (key: name with '@').</summary>
    public Dictionary<string, string> Bindings { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Parameters compared with or assigned to columns of different types.</summary>
    public Dictionary<string, List<string>> Conflicts { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Parameters used as a table (table-valued parameters).</summary>
    public HashSet<string> TableParameters { get; } = new(StringComparer.OrdinalIgnoreCase);

    public ResultShape Shape { get; set; }

    public List<ResultColumn> Columns { get; } = new();

    /// <summary>The result uses '*', so its columns aren't all known.</summary>
    public bool HasStar { get; set; }

    /// <summary>
    /// The SQL to send instead of the declared one, or null. OUTPUT rows go through a table variable
    /// (OUTPUT ... INTO), because a plain OUTPUT clause fails on a table with enabled triggers.
    /// </summary>
    public string? RewrittenSql { get; set; }

    /// <summary>The batch modifies data somewhere.</summary>
    public bool HasDataModification { get; set; }

    /// <summary>
    /// The batch returns no rows and every statement that can run last modifies data, so @@ROWCOUNT
    /// after it is that statement's count (PRINT, SET, COMMIT and the like reset it).
    /// </summary>
    public bool RowCountApplies { get; set; }

    /// <summary>The batch as the base query of a SqlSource&lt;T&gt;.</summary>
    public BaseQuery? Base { get; set; }

    /// <summary>Every OPENJSON(@variable) table source (1.4.0 S5), in order.</summary>
    public List<JsonUse> JsonUses { get; } = new();

    /// <summary>The table column types each OPENJSON WITH column meets.</summary>
    public List<JsonMeet> JsonMeets { get; } = new();

    /// <summary>Variables used anywhere but as OPENJSON's first argument.</summary>
    public HashSet<string> OtherVariableUses { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Parameters that meet a typed column only through a derived table (1.4.0 S6).</summary>
    public Dictionary<string, string> DerivedBindings { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Parameters that meet derived columns of different types (1.4.0 S6).</summary>
    public Dictionary<string, List<string>> DerivedConflicts { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Analyses a T-SQL batch against the table metadata: the parameters, the types they bind to (the
/// columns they are compared with or assigned to), and the result columns of the final statement.
/// Each query block has its own scope (correlated subqueries see the outer ones); SET and INSERT
/// columns resolve against the modified table only. Columns of CTEs, derived tables, temp tables
/// without CREATE TABLE, functions and procedures are unknown at build time, and are not reported.
/// </summary>
internal static class SqlBinder
{
    /// <summary>Binds, turning a binder bug into a per-query failure (OMSQL018) instead of a generator crash.</summary>
    public static BoundSql BindSafely(string sql, MetadataModel metadata)
    {
        try
        {
            return BoundSql.From(sql, Bind(sql, metadata));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return BoundSql.Failed(sql, exception.GetType().Name + ": " + exception.Message);
        }
    }

    public static BindResult Bind(string sql, MetadataModel metadata)
    {
        var result = new BindResult();
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        TSqlFragment fragment;
        IList<ParseError> errors;
        using (var reader = new StringReader(sql))
        {
            fragment = parser.Parse(reader, out errors);
        }

        if (errors.Count > 0)
        {
            var e = errors[0];
            result.ParseError = $"{e.Message} (line {e.Line}, column {e.Column})";
            return result;
        }

        var batches = ((TSqlScript)fragment).Batches;
        if (batches.Count > 1)
        {
            result.ParseError = "GO separates batches in tools such as sqlcmd; a command is one batch, so split the SQL into several methods";
            return result;
        }

        // Flatten control flow (IF/ELSE, BEGIN/END, TRY/CATCH, WHILE) into units bound one by one.
        var topLevel = batches.SelectMany(b => b.Statements).ToList();
        result.Base = ReadBase(sql, topLevel);
        var units = new List<TSqlFragment>();
        foreach (var statement in topLevel)
        {
            Flatten(statement, units);
        }

        var statements = units.OfType<TSqlStatement>().ToList();
        var context = new BindContext(metadata, sql, result);
        foreach (var statement in statements)
        {
            context.CollectDeclarations(statement);
        }

        var producing = statements.Where(ProducesResultSet).ToList();
        if (producing.Count > 1)
        {
            result.Errors.Add(new BindError(SqlDiagnostics.MultipleResultSets));
        }

        var last = producing.LastOrDefault();
        result.Shape = last switch
        {
            null => ResultShape.None,
            ExecuteStatement => ResultShape.Unknown,
            _ => ResultShape.Known,
        };
        result.HasDataModification = statements.Any(s => s is DataModificationStatement);
        result.RowCountApplies = last is null && topLevel.Count > 0 && EndsWithDataModification(topLevel[topLevel.Count - 1]);

        foreach (var unit in units)
        {
            unit.Accept(new StatementBinder(context, unit, ReferenceEquals(unit, last)));
        }

        if (last is DataModificationStatement dml && topLevel.Contains(dml))
        {
            result.RewrittenSql = RouteOutputThroughTable(sql, dml, result.Columns);
            if (result.RewrittenSql is not null)
            {
                // The rows now come from the table variable: record its types (what SQL Server describes).
                for (var i = 0; i < result.Columns.Count; i++)
                {
                    result.Columns[i] = result.Columns[i] with { StoreType = TableVariableType(result.Columns[i].StoreType!) };
                }
            }
        }

        return result;
    }

    /// <summary>
    /// The batch as a SqlSource's base (ADR 0004 D3): OData wraps it as a derived table, so it must be one SELECT
    /// without a top-level WITH (SQL Server cannot nest a CTE in a derived table), and its top level must neither sort,
    /// page nor redirect rows. Offsets cut the SQL text where ScriptDom found the query, so the text it leaves outside
    /// must be whitespace, comments and ';' (<see cref="TextOutside"/>).
    /// </summary>
    private static BaseQuery ReadBase(string sql, List<TSqlStatement> topLevel)
    {
        var none = EquatableArray<string>.Empty;
        if (topLevel.Count != 1 || topLevel[0] is not SelectStatement select)
        {
            return new BaseQuery(topLevel.Count == 1 ? "its statement is not a SELECT" : $"it has {topLevel.Count} statements", none, -1, -1, EquatableArray<VariableSpan>.Empty);
        }

        if (select.WithCtesAndXmlNamespaces is not null)
        {
            return new BaseQuery("SQL Server cannot nest a WITH (CTE) in a derived table; rewrite it as a subquery (derived table), view, or inline table-valued function", none, -1, -1, EquatableArray<VariableSpan>.Empty);
        }

        var query = select.QueryExpression;
        var clauses = new List<string>();
        var inner = query;
        while (inner is QueryParenthesisExpression paren)
        {
            CollectQueryClauses(paren, clauses);
            inner = paren.QueryExpression;
        }

        CollectQueryClauses(inner, clauses);

        if (select.Into is not null)
        {
            clauses.Add("INTO");
        }

        if (select.OptimizerHints.Count > 0)
        {
            clauses.Add("OPTION");
        }

        var variables = new VariableCollector();
        select.Accept(variables);

        // A top-level clause is OMSQL024 already (OPTION, too, lies outside the query).
        var (selectStart, selectEnd) = (query.StartOffset, query.StartOffset + query.FragmentLength);
        var outside = clauses.Count == 0 ? TextOutside(sql, select, selectStart, selectEnd) : null;
        var problem = outside is null
            ? null
            : $"the SQL Server parser leaves '{outside}' outside its query, so the query OData composes would lose it; give the table in front of it an alias (FROM dbo.t FOR SYSTEM_TIME ALL AS t), or move it into a derived table";
        return new BaseQuery(problem, EquatableArray<string>.From(clauses), selectStart, selectEnd, EquatableArray<VariableSpan>.From(variables.Spans));

        static void CollectQueryClauses(QueryExpression q, List<string> list)
        {
            if (q is QuerySpecification { TopRowFilter: not null } && !list.Contains("TOP"))
            {
                list.Add("TOP");
            }

            if (q.OrderByClause is not null && !list.Contains("ORDER BY"))
            {
                list.Add("ORDER BY");
            }

            if (q.OffsetClause is not null && !list.Contains("OFFSET/FETCH"))
            {
                list.Add("OFFSET/FETCH");
            }

            if (q.ForClause is not null && !list.Contains("FOR"))
            {
                list.Add("FOR");
            }
        }
    }

    /// <summary>
    /// The text that ScriptDom leaves outside the query part cut out of a base, from the first token that is not
    /// whitespace, a comment or ';', to the last such token after it; null if there is none. An extent may end early:
    /// before a trailing FOR SYSTEM_TIME clause of an unaliased table, or before the last ')' of FOR SYSTEM_TIME
    /// CONTAINED IN (…), and the composed query would lose what the cut leaves out (a wider result, or Msg 102).
    /// </summary>
    private static string? TextOutside(string sql, SelectStatement select, int selectStart, int selectEnd)
    {
        var tokens = select.ScriptTokenStream;
        int first = -1, last = -1;
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Offset >= selectStart && token.Offset < selectEnd)
            {
                if (first >= 0)
                {
                    break;
                }

                continue;
            }

            if (token.TokenType is TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment
                or TSqlTokenType.Semicolon or TSqlTokenType.EndOfFile)
            {
                continue;
            }

            first = first < 0 ? i : first;
            last = i;
        }

        return first < 0 ? null : sql.Substring(tokens[first].Offset, tokens[last].Offset + (tokens[last].Text ?? "").Length - tokens[first].Offset);
    }

    private sealed class VariableCollector : TSqlFragmentVisitor
    {
        public List<VariableSpan> Spans { get; } = new();

        public override void Visit(VariableReference node) => Spans.Add(new VariableSpan(node.Name, node.StartOffset, node.FragmentLength));
    }

    /// <summary>
    /// DECLARE @t TABLE (...); DML ... OUTPUT cols INTO @t ...; SELECT cols FROM @t; — the same rows,
    /// and it works on tables with triggers. Needs every column's type (table columns, CAST, $action);
    /// otherwise the SQL is sent as written.
    /// </summary>
    private static string? RouteOutputThroughTable(string sql, DataModificationStatement statement, List<ResultColumn> columns)
    {
        var output = OutputOf(statement);
        if (output is null || columns.Count == 0
            || columns.Any(c => c.Name.Length == 0 || c.StoreType is null)
            || columns.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != columns.Count)
        {
            return null;
        }

        const string Table = "@__oam_output";
        var names = columns.Select(c => "[" + c.Name.Replace("]", "]]") + "]").ToList();
        // NOT NULL where the column can't be NULL, so the batch is described as precisely as the plain OUTPUT.
        var declare = "DECLARE " + Table + " TABLE (" + string.Join(", ", columns.Select((c, i) => names[i] + " " + TableVariableType(c.StoreType!) + (c.Nullable == false ? " NOT NULL" : " NULL"))) + ");\n";
        var intoAt = output.StartOffset + output.FragmentLength;
        var end = statement.StartOffset + statement.FragmentLength;
        var terminator = sql[end - 1] == ';' ? "" : ";";
        var select = terminator + "\nSELECT " + string.Join(", ", names) + " FROM " + Table + ";";
        return declare + sql.Substring(0, intoAt) + " INTO " + Table + sql.Substring(intoAt, end - intoAt) + select + sql.Substring(end);
    }

    /// <summary>
    /// The table variable's column type. rowversion becomes binary(8) (the 8 bytes callers compare).
    /// char/varchar/text become Unicode: a table variable takes the database's default collation, so a
    /// varchar column in another collation would lose its characters ('?') on the way through.
    /// </summary>
    private static string TableVariableType(string storeType)
    {
        if (!StoreType.TryParse(storeType, out var type))
        {
            return storeType;
        }

        return type.Name switch
        {
            "rowversion" or "timestamp" => "binary(8)",
            "char" => type.Size is > 0 and <= 4000 ? $"nchar({type.Size})" : "nvarchar(max)",
            "varchar" => type.Size is > 0 and <= 4000 ? $"nvarchar({type.Size})" : "nvarchar(max)",
            "text" => "nvarchar(max)",
            _ => storeType,
        };
    }

    /// <summary>Whether every statement that can run last is an INSERT, UPDATE, DELETE or MERGE.</summary>
    private static bool EndsWithDataModification(TSqlStatement statement) =>
        statement switch
        {
            DataModificationStatement => true,
            IfStatement branch => branch.ElseStatement is not null
                && EndsWithDataModification(branch.ThenStatement)
                && EndsWithDataModification(branch.ElseStatement),
            BeginEndBlockStatement block => block.StatementList.Statements.Count > 0
                && EndsWithDataModification(block.StatementList.Statements[block.StatementList.Statements.Count - 1]),
            _ => false, // TRY/CATCH, WHILE and everything else: the count isn't the DML's
        };

    private static void Flatten(TSqlStatement statement, List<TSqlFragment> units)
    {
        switch (statement)
        {
            case IfStatement branch:
                units.Add(branch.Predicate);
                Flatten(branch.ThenStatement, units);
                if (branch.ElseStatement is not null)
                {
                    Flatten(branch.ElseStatement, units);
                }

                break;
            case WhileStatement loop:
                units.Add(loop.Predicate);
                Flatten(loop.Statement, units);
                break;
            case BeginEndBlockStatement block:
                foreach (var inner in block.StatementList.Statements)
                {
                    Flatten(inner, units);
                }

                break;
            case TryCatchStatement tryCatch:
                foreach (var inner in tryCatch.TryStatements.Statements.Concat(tryCatch.CatchStatements.Statements))
                {
                    Flatten(inner, units);
                }

                break;
            default:
                units.Add(statement);
                break;
        }
    }

    private static bool ProducesResultSet(TSqlStatement statement) =>
        statement switch
        {
            SelectStatement select => select.Into is null && FirstQuery(select.QueryExpression)?.SelectElements.Any(e => e is not SelectSetVariable) == true,
            DataModificationStatement dml => OutputOf(dml) is not null,
            ExecuteStatement => true,
            _ => false,
        };

    private static OutputClause? OutputOf(TSqlStatement statement) =>
        statement switch
        {
            InsertStatement insert => insert.InsertSpecification.OutputClause,
            UpdateStatement update => update.UpdateSpecification.OutputClause,
            DeleteStatement delete => delete.DeleteSpecification.OutputClause,
            MergeStatement merge => merge.MergeSpecification.OutputClause,
            _ => null,
        };

    internal static QuerySpecification? FirstQuery(QueryExpression? query) =>
        query switch
        {
            QuerySpecification spec => spec,
            QueryParenthesisExpression parens => FirstQuery(parens.QueryExpression),
            BinaryQueryExpression binary => FirstQuery(binary.FirstQueryExpression),
            _ => null,
        };

    private sealed class Source
    {
        public Source(string? schema, string? table, string? localTable)
        {
            Schema = schema;
            Table = table;
            LocalTable = localTable;
        }

        public static Source Unknown { get; } = new(null, null, null);

        public string? Schema { get; }

        public string? Table { get; }

        /// <summary>A table variable or a temp table created in the batch.</summary>
        public string? LocalTable { get; }

        public bool IsKnown => Table is not null || LocalTable is not null;
    }

    private sealed class Entry
    {
        public Entry(Source source, bool nullable, JsonUse? json = null, List<DerivedColumn>? derived = null)
        {
            Source = source;
            Nullable = nullable;
            Json = json;
            Derived = derived;
        }

        /// <summary>A derived table's columns as far as known (1.4.0 S6): unknown to binding as before, used for SqlSource only.</summary>
        public List<DerivedColumn>? Derived { get; }

        public Source Source { get; }

        /// <summary>An OPENJSON(@variable) source: unknown to binding as before, known to the JSON checks only.</summary>
        public JsonUse? Json { get; }

        /// <summary>The outer side of an outer join (or OUTER APPLY): its columns can be null.</summary>
        public bool Nullable { get; }
    }

    private sealed record DerivedColumn(string Name, string? Type, bool? Nullable);

    private sealed class Scope
    {
        public Dictionary<string, Entry> Aliases { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<Entry> Entries { get; } = new();
    }

    private sealed class BindContext
    {
        private readonly HashSet<string> _declared = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<(string Name, string Type, bool Nullable)>> _localTables = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _reported = new(StringComparer.OrdinalIgnoreCase);

        public BindContext(MetadataModel metadata, string sql, BindResult result)
        {
            Metadata = metadata;
            Sql = sql;
            Result = result;
        }

        public MetadataModel Metadata { get; }

        public string Sql { get; }

        public BindResult Result { get; }

        public bool IsLocalTable(string name) => _localTables.ContainsKey(name);

        public void CollectDeclarations(TSqlStatement statement)
        {
            switch (statement)
            {
                case DeclareVariableStatement declare:
                    foreach (var element in declare.Declarations)
                    {
                        _declared.Add(element.VariableName.Value);
                    }

                    break;
                case DeclareTableVariableStatement table:
                    _declared.Add(table.Body.VariableName.Value);
                    _localTables[table.Body.VariableName.Value] = Columns(table.Body.Definition);
                    break;
                case CreateTableStatement create when create.Definition is not null && create.SchemaObjectName.BaseIdentifier.Value.StartsWith("#", StringComparison.Ordinal):
                    _localTables[create.SchemaObjectName.BaseIdentifier.Value] = Columns(create.Definition);
                    break;
            }
        }

        private static List<(string, string, bool)> Columns(TableDefinition definition) =>
            definition.ColumnDefinitions
                .Select(c => (c.ColumnIdentifier.Value, TypeText(c.DataType) ?? "", c.Constraints.OfType<NullableConstraintDefinition>().FirstOrDefault()?.Nullable ?? true))
                .ToList();

        public bool TryGetColumn(Source source, string name, out string? type, out bool nullable)
        {
            type = null;
            nullable = false;
            if (source.LocalTable is not null)
            {
                if (_localTables.TryGetValue(source.LocalTable, out var columns))
                {
                    foreach (var c in columns)
                    {
                        if (Same(c.Name, name))
                        {
                            type = c.Type.Length == 0 ? null : c.Type;
                            nullable = c.Nullable;
                            return true;
                        }
                    }
                }

                return false;
            }

            if (Metadata.TryGetColumn(source.Schema, source.Table, name, out var column) && column is not null)
            {
                type = column.StoreType;
                nullable = column.IsNullable;
                return true;
            }

            return false;
        }

        public bool TableExists(string schema, string table) =>
            Metadata.TableExists(schema, table);

        public void NoteVariable(string name)
        {
            if (!_declared.Contains(name) && !Result.Parameters.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                Result.Parameters.Add(name);
            }
        }

        /// <summary>Records that a parameter meets a column of <paramref name="type"/>.</summary>
        public void AddBinding(string variable, string type)
        {
            if (_declared.Contains(variable))
            {
                return;
            }

            if (!Result.Bindings.TryGetValue(variable, out var existing))
            {
                Result.Bindings[variable] = type;
                return;
            }

            if (string.Equals(Normalize(existing), Normalize(type), StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // Same string/binary type of different lengths: the longer one fits both.
            if (StoreType.TryParse(existing, out var a) && StoreType.TryParse(type, out var b)
                && a.Name == b.Name && a.Precision == b.Precision && a.Scale == b.Scale && (a.Size != 0 || b.Size != 0))
            {
                if (a.Size != -1 && (b.Size == -1 || b.Size > a.Size))
                {
                    Result.Bindings[variable] = type;
                }

                return;
            }

            if (!Result.Conflicts.TryGetValue(variable, out var list))
            {
                Result.Conflicts[variable] = list = new List<string> { existing };
            }

            if (!list.Contains(type, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(type);
            }
        }

        /// <summary>A type implied by syntax (TOP, OFFSET, CAST) is used only when no column gives one.</summary>
        public void AddRule(string variable, string type)
        {
            if (!_declared.Contains(variable) && !Result.Bindings.ContainsKey(variable))
            {
                Result.Bindings[variable] = type;
            }
        }

        public void Report(string key, DiagnosticDescriptor descriptor, params string[] arguments)
        {
            if (_reported.Add(descriptor.Id + ":" + key))
            {
                Result.Errors.Add(new BindError(descriptor, arguments));
            }
        }

        public string Text(TSqlFragment fragment) =>
            fragment.StartOffset >= 0 && fragment.StartOffset + fragment.FragmentLength <= Sql.Length
                ? Sql.Substring(fragment.StartOffset, fragment.FragmentLength)
                : fragment.GetType().Name;

        private static string Normalize(string type) => type.Replace(" ", "");
    }

    /// <summary>Binds one statement (or an IF/WHILE predicate) with a scope per query block.</summary>
    private sealed class StatementBinder : TSqlFragmentVisitor
    {
        private readonly BindContext _context;
        private readonly bool _isResult;
        private readonly QuerySpecification? _resultQuery;
        private readonly OutputClause? _resultOutput;
        private readonly bool _resultIsUnion;
        private readonly QueryExpression? _resultExpression;
        private readonly HashSet<string> _ctes = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<Scope> _scopes = new();
        private Entry? _target;
        private readonly HashSet<VariableReference> _jsonArguments = new();
        private int _quiet;
        private readonly Dictionary<QuerySpecification, (JsonUse Use, string Column)?[]> _jsonSelects = new();
        private readonly Dictionary<QueryExpression, List<DerivedColumn>?> _derivedCache = new();
        private bool _insertedNullable;
        private bool _deletedNullable;

        public StatementBinder(BindContext context, TSqlFragment unit, bool isResult)
        {
            _context = context;
            _isResult = isResult;
            if (unit is StatementWithCtesAndXmlNamespaces { WithCtesAndXmlNamespaces: { } with })
            {
                foreach (var cte in with.CommonTableExpressions)
                {
                    _ctes.Add(cte.ExpressionName.Value.TrimEnd(' '));   // SQL Server ignores trailing spaces in names
                }
            }

            if (isResult && unit is SelectStatement select)
            {
                _resultQuery = FirstQuery(select.QueryExpression);
                _resultIsUnion = select.QueryExpression is not QuerySpecification;
                _resultExpression = select.QueryExpression;
            }
            else if (isResult && unit is TSqlStatement statement)
            {
                _resultOutput = OutputOf(statement);
            }
        }

        // ---- scopes -------------------------------------------------------------------------

        public override void ExplicitVisit(QuerySpecification node)
        {
            var scope = Push();
            RegisterFrom(scope, node.FromClause);
            if (_context.Result.JsonUses.Count > 0)
            {
                _jsonSelects[node] = node.SelectElements
                    .Select(e => e is SelectScalarExpression scalar ? JsonColumnOf(scalar.Expression) : null)
                    .ToArray();
            }

            if (_isResult && ReferenceEquals(node, _resultQuery))
            {
                CollectResult(node.SelectElements, _resultIsUnion);
                if (_resultIsUnion && DerivedColumnsOf(_resultExpression) is { } branches)
                {
                    // UNION [ALL] at the top: the branches' types where they agree, for SqlSource only (1.4.0 S6).
                    var columns = _context.Result.Columns;
                    for (var i = 0; i < columns.Count && i < branches.Count; i++)
                    {
                        columns[i] = columns[i] with { DerivedStoreType = branches[i].Type, DerivedNullable = branches[i].Nullable };
                    }
                }
            }

            base.ExplicitVisit(node);
            Pop();
        }

        public override void ExplicitVisit(UpdateSpecification node)
        {
            var scope = Push();
            RegisterFrom(scope, node.FromClause);
            _target = ResolveTarget(scope, node.Target, null);
            foreach (var set in node.SetClauses.OfType<AssignmentSetClause>())
            {
                BindToTarget(set.Column, set.NewValue);
            }

            base.ExplicitVisit(node);
            Pop();
        }

        public override void ExplicitVisit(DeleteSpecification node)
        {
            var scope = Push();
            RegisterFrom(scope, node.FromClause);
            _target = ResolveTarget(scope, node.Target, null);
            base.ExplicitVisit(node);
            Pop();
        }

        public override void ExplicitVisit(InsertSpecification node)
        {
            var scope = Push();
            _target = ResolveTarget(scope, node.Target, null);
            var target = _target;
            BindInsert(node.Columns, node.InsertSource);
            base.ExplicitVisit(node);

            // INSERT … SELECT j.a, … FROM OPENJSON(@p) WITH (…) AS j: each WITH column meets its target column.
            if (target is { Source.IsKnown: true } && node.InsertSource is SelectInsertSource select
                && FirstQuery(select.Select) is { } query && _jsonSelects.TryGetValue(query, out var selected))
            {
                for (var i = 0; i < selected.Length && i < node.Columns.Count; i++)
                {
                    if (selected[i] is { } json && LastIdentifier(node.Columns[i]) is { } name
                        && _context.TryGetColumn(target.Source, name, out var type, out _) && type is not null)
                    {
                        _context.Result.JsonMeets.Add(new JsonMeet(json.Use.Variable, json.Column, type, json.Use.Index));
                    }
                }
            }

            Pop();
        }

        public override void ExplicitVisit(MergeSpecification node)
        {
            // MERGE's OUTPUT: INSERTED.* is NULL on rows a DELETE action handled, DELETED.* on inserted rows.
            _insertedNullable = node.ActionClauses.Any(a => a.Action is DeleteMergeAction);
            _deletedNullable = node.ActionClauses.Any(a => a.Action is InsertMergeAction);
            var scope = Push();
            _target = ResolveTarget(scope, node.Target, node.TableAlias?.Value);
            Register(scope, node.TableReference, false);
            foreach (var action in node.ActionClauses)
            {
                switch (action.Action)
                {
                    case UpdateMergeAction update:
                        foreach (var set in update.SetClauses.OfType<AssignmentSetClause>())
                        {
                            BindToTarget(set.Column, set.NewValue);
                        }

                        break;
                    case InsertMergeAction insert:
                        BindInsert(insert.Columns, insert.Source);
                        break;
                }
            }

            base.ExplicitVisit(node);
            Pop();
        }

        public override void ExplicitVisit(OutputClause node)
        {
            if (_isResult && ReferenceEquals(node, _resultOutput))
            {
                CollectResult(node.SelectColumns, false);
            }

            base.ExplicitVisit(node);
        }

        // ---- parameters ---------------------------------------------------------------------

        public override void ExplicitVisit(VariableReference node)
        {
            _context.NoteVariable(node.Name);
            if (!_jsonArguments.Contains(node))
            {
                _context.Result.OtherVariableUses.Add(node.Name);
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(ExecuteParameter node)
        {
            // In "EXEC p @name = @value" only the value is ours; @name belongs to the procedure.
            node.ParameterValue?.Accept(this);
        }

        public override void ExplicitVisit(BooleanComparisonExpression node)
        {
            Bind(node.FirstExpression, node.SecondExpression);
            Bind(node.SecondExpression, node.FirstExpression);
            Meet(node.FirstExpression, node.SecondExpression);
            Meet(node.SecondExpression, node.FirstExpression);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(LikePredicate node)
        {
            // Trailing blanks in a LIKE pattern are significant: a char(n) parameter would pad "N%"
            // to "N% " and match nothing, so a pattern takes the variable-length type.
            Bind(node.FirstExpression, node.SecondExpression, variableLength: true);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(BooleanTernaryExpression node)
        {
            Bind(node.FirstExpression, node.SecondExpression);
            Bind(node.FirstExpression, node.ThirdExpression);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(InPredicate node)
        {
            foreach (var value in node.Values)
            {
                Bind(node.Expression, value);
            }

            base.ExplicitVisit(node);

            // x IN (SELECT value FROM OPENJSON(@p) WITH (value … '$')): the subquery's column meets x.
            if (FirstQuery(node.Subquery?.QueryExpression) is { } query && _jsonSelects.TryGetValue(query, out var selected)
                && selected.Length == 1 && selected[0] is { } json
                && Unwrap(node.Expression) is ColumnReferenceExpression column && ResolveColumn(column, out var type, out _) && type is not null)
            {
                _context.Result.JsonMeets.Add(new JsonMeet(json.Use.Variable, json.Column, type, json.Use.Index));
            }
        }

        public override void ExplicitVisit(TopRowFilter node)
        {
            Rule(node.Expression, "int");
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(OffsetClause node)
        {
            Rule(node.OffsetExpression, "int");
            Rule(node.FetchExpression, "int");
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(CastCall node)
        {
            if (TypeText(node.DataType) is { } type)
            {
                Rule(node.Parameter, type);
            }

            base.ExplicitVisit(node);
        }

        private void Bind(ScalarExpression? columnSide, ScalarExpression? valueSide, bool variableLength = false)
        {
            if (Unwrap(columnSide) is ColumnReferenceExpression column
                && Unwrap(valueSide) is VariableReference variable)
            {
                if (ResolveColumn(column, out var type, out _) && type is not null)
                {
                    _context.AddBinding(variable.Name, variableLength ? VariableLength(type) : type);
                }
                else if (DerivedOf(column) is { Type: { } derived })
                {
                    AddDerivedBinding(variable.Name, variableLength ? VariableLength(derived) : derived);
                }
            }
        }

        /// <summary>A derived binding, merged as <see cref="BindContext.AddBinding"/> merges: types that differ are a conflict.</summary>
        private void AddDerivedBinding(string variable, string type)
        {
            var result = _context.Result;
            if (!result.DerivedBindings.TryGetValue(variable, out var existing))
            {
                result.DerivedBindings[variable] = type;
                return;
            }

            if (string.Equals(existing.Replace(" ", ""), type.Replace(" ", ""), StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (StoreType.TryParse(existing, out var a) && StoreType.TryParse(type, out var b)
                && a.Name == b.Name && a.Precision == b.Precision && a.Scale == b.Scale && (a.Size != 0 || b.Size != 0))
            {
                if (a.Size != -1 && (b.Size == -1 || b.Size > a.Size))
                {
                    result.DerivedBindings[variable] = type;
                }

                return;
            }

            if (!result.DerivedConflicts.TryGetValue(variable, out var list))
            {
                result.DerivedConflicts[variable] = list = new List<string> { existing };
            }

            if (!list.Contains(type, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(type);
            }
        }

        private void Report(string key, DiagnosticDescriptor descriptor, params string[] arguments)
        {
            if (_quiet == 0)
            {
                _context.Report(key, descriptor, arguments);
            }
        }

        /// <summary>
        /// The columns a derived table (or a UNION of queries) returns, with the type of each that is a plain column
        /// reference (through further derived tables at any depth) or a CAST/CONVERT, and the type of a UNION's column
        /// where its branches agree (1.4.0 S6). Worked out quietly: no diagnostic, no OPENJSON source recorded. Null when
        /// a branch selects '*'.
        /// </summary>
        private List<DerivedColumn>? DerivedColumnsOf(QueryExpression? query)
        {
            if (query is null)
            {
                return null;
            }

            if (_derivedCache.TryGetValue(query, out var cached))
            {
                return cached;
            }

            List<DerivedColumn>? computed;
            switch (query)
            {
                case QueryParenthesisExpression parenthesis:
                    computed = DerivedColumnsOf(parenthesis.QueryExpression);
                    break;
                case BinaryQueryExpression binary:
                    var first = DerivedColumnsOf(binary.FirstQueryExpression);
                    var second = DerivedColumnsOf(binary.SecondQueryExpression);
                    if (first is null || second is null || first.Count != second.Count)
                    {
                        computed = first?.Select(c => c with { Type = null, Nullable = null }).ToList();
                    }
                    else
                    {
                        computed = first.Select((c, i) => c with
                        {
                            Type = c.Type is not null && second[i].Type is not null && string.Equals(c.Type.Replace(" ", ""), second[i].Type!.Replace(" ", ""), StringComparison.OrdinalIgnoreCase) ? c.Type : null,
                            Nullable = c.Nullable is null || second[i].Nullable is null ? null : c.Nullable.Value || second[i].Nullable!.Value,
                        }).ToList();
                    }

                    break;
                case QuerySpecification specification:
                    // ROLLUP, CUBE and GROUPING SETS add rows whose grouped columns are NULL: nullability unknown.
                    var regrouped = specification.GroupByClause is { } groupBy
                        && (groupBy.GroupByOption != GroupByOption.None
                            || groupBy.GroupingSpecifications.Any(g => g is RollupGroupingSpecification or CubeGroupingSpecification or GroupingSetsGroupingSpecification));
                    _quiet++;
                    var scope = Push();
                    try
                    {
                        RegisterFrom(scope, specification.FromClause);
                        var columns = new List<DerivedColumn>();
                        var hasStar = false;
                        foreach (var element in specification.SelectElements)
                        {
                            if (element is not SelectScalarExpression scalar)
                            {
                                hasStar = true;
                                break;
                            }

                            var expression = Unwrap(scalar.Expression);
                            var name = scalar.ColumnName?.Value ?? (expression is ColumnReferenceExpression c ? LastIdentifier(c) : null) ?? "";
                            columns.Add(expression switch
                            {
                                ColumnReferenceExpression column when ResolveColumn(column, out var type, out var nullable) => new DerivedColumn(name, type, nullable),
                                ColumnReferenceExpression column => DerivedOf(column) is { } inner ? inner with { Name = name } : new DerivedColumn(name, null, null),
                                CastCall cast => new DerivedColumn(name, WithCastLength(TypeText(cast.DataType)), null),
                                ConvertCall convert => new DerivedColumn(name, WithCastLength(TypeText(convert.DataType)), null),
                                _ => new DerivedColumn(name, null, null),
                            });
                        }

                        computed = hasStar ? null : (regrouped ? columns.Select(c => c with { Nullable = null }).ToList() : columns);
                    }
                    finally
                    {
                        Pop();
                        _quiet--;
                    }

                    break;
                default:
                    computed = null;
                    break;
            }

            _derivedCache[query] = computed;
            return computed;
        }

        /// <summary>
        /// The derived-table column an expression reads: qualified by the derived table's alias, or unqualified in a scope
        /// whose only source that may hold the name is a derived table (innermost scope first).
        /// </summary>
        private DerivedColumn? DerivedOf(ColumnReferenceExpression column)
        {
            if (column.ColumnType != ColumnType.Regular || column.MultiPartIdentifier is not { } parts)
            {
                return null;
            }

            var name = parts.Identifiers[parts.Identifiers.Count - 1].Value;
            if (parts.Identifiers.Count >= 2)
            {
                var entry = Lookup(parts.Identifiers[parts.Identifiers.Count - 2].Value);
                return entry?.Derived?.FirstOrDefault(c => Same(c.Name, name)) is { } found
                    ? found with { Nullable = found.Nullable is { } n ? n || entry.Nullable : null }
                    : null;
            }

            for (var i = _scopes.Count - 1; i >= 0; i--)
            {
                var holders = _scopes[i].Entries
                    .Where(e => e.Derived is { } derived ? derived.Any(c => Same(c.Name, name)) : !e.Source.IsKnown || _context.TryGetColumn(e.Source, name, out _, out _))
                    .ToList();
                if (holders.Count == 1 && holders[0].Derived?.FirstOrDefault(c => Same(c.Name, name)) is { } only)
                {
                    return only with { Nullable = only.Nullable is { } n ? n || holders[0].Nullable : null };
                }

                if (holders.Count > 0)
                {
                    return null;
                }
            }

            return null;
        }

        private static string VariableLength(string type) =>
            type.StartsWith("char", StringComparison.OrdinalIgnoreCase) ? "var" + type
            : type.StartsWith("nchar", StringComparison.OrdinalIgnoreCase) ? "nvar" + type.Substring(1)
            : type;

        private void BindToTarget(ColumnReferenceExpression? column, ScalarExpression? value)
        {
            if (column is null || _target is null || !_target.Source.IsKnown || LastIdentifier(column) is not { } name)
            {
                return;
            }

            if (!_context.TryGetColumn(_target.Source, name, out var type, out _))
            {
                Report("column:" + name, SqlDiagnostics.UnknownObject, $"{_target.Source.Table ?? _target.Source.LocalTable}.{name}", "column");
            }
            else if (type is not null && Unwrap(value) is VariableReference variable)
            {
                _context.AddBinding(variable.Name, type);
            }
            else if (type is not null && JsonColumnOf(value) is { } json)
            {
                _context.Result.JsonMeets.Add(new JsonMeet(json.Use.Variable, json.Column, type, json.Use.Index));
            }
        }

        /// <summary>A WITH column of an OPENJSON source compared with a typed table column.</summary>
        private void Meet(ScalarExpression? jsonSide, ScalarExpression? otherSide)
        {
            if (JsonColumnOf(jsonSide) is { } json && Unwrap(otherSide) is ColumnReferenceExpression other
                && ResolveColumn(other, out var type, out _) && type is not null)
            {
                _context.Result.JsonMeets.Add(new JsonMeet(json.Use.Variable, json.Column, type, json.Use.Index));
            }
        }

        /// <summary>
        /// The OPENJSON WITH column an expression reads: qualified by the source's alias, or unqualified in a scope whose
        /// only source that may hold the name is an OPENJSON one (innermost scope first).
        /// </summary>
        private (JsonUse Use, string Column)? JsonColumnOf(ScalarExpression? expression)
        {
            if (_context.Result.JsonUses.Count == 0
                || Unwrap(expression) is not ColumnReferenceExpression { ColumnType: ColumnType.Regular, MultiPartIdentifier: { } parts })
            {
                return null;
            }

            var name = parts.Identifiers[parts.Identifiers.Count - 1].Value;
            if (parts.Identifiers.Count >= 2)
            {
                var entry = Lookup(parts.Identifiers[parts.Identifiers.Count - 2].Value);
                var column = entry?.Json?.Columns.FirstOrDefault(c => Same(c.Name, name));
                return column is null ? null : (entry!.Json!, column.Name);
            }

            for (var i = _scopes.Count - 1; i >= 0; i--)
            {
                var holders = _scopes[i].Entries
                    .Where(e => e.Json is { } use ? use.Columns.Any(c => Same(c.Name, name)) : !e.Source.IsKnown || _context.TryGetColumn(e.Source, name, out _, out _))
                    .ToList();
                if (holders.Count == 1 && holders[0].Json is { } only)
                {
                    return (only, only.Columns.First(c => Same(c.Name, name)).Name);
                }

                if (holders.Count > 0)
                {
                    return null;
                }
            }

            return null;
        }

        private void BindInsert(IList<ColumnReferenceExpression> columns, InsertSource? source)
        {
            switch (source)
            {
                case ValuesInsertSource values:
                    foreach (var row in values.RowValues)
                    {
                        for (var i = 0; i < row.ColumnValues.Count && i < columns.Count; i++)
                        {
                            BindToTarget(columns[i], row.ColumnValues[i]);
                        }
                    }

                    break;
                case SelectInsertSource select when FirstQuery(select.Select) is { } query:
                    for (var i = 0; i < query.SelectElements.Count && i < columns.Count; i++)
                    {
                        if (query.SelectElements[i] is SelectScalarExpression scalar)
                        {
                            BindToTarget(columns[i], scalar.Expression);
                        }
                    }

                    break;
            }
        }

        private void Rule(ScalarExpression? expression, string type)
        {
            if (Unwrap(expression) is VariableReference variable)
            {
                _context.AddRule(variable.Name, type);
            }
        }

        // ---- result columns -----------------------------------------------------------------

        private void CollectResult(IList<SelectElement> elements, bool isUnion)
        {
            var result = _context.Result;
            foreach (var element in elements)
            {
                switch (element)
                {
                    case SelectStarExpression:
                        result.HasStar = true;
                        result.Errors.Add(new BindError(SqlDiagnostics.SelectStar));
                        break;
                    case SelectScalarExpression scalar:
                        var expression = Unwrap(scalar.Expression);
                        var name = scalar.ColumnName?.Value ?? (expression is ColumnReferenceExpression c ? LastIdentifier(c) : null);
                        string? type = null;
                        bool? nullable = null;
                        DerivedColumn? derivedColumn = null;
                        var fromCast = false;
                        if (!isUnion)
                        {
                            switch (expression)
                            {
                                case ColumnReferenceExpression { ColumnType: ColumnType.PseudoColumnAction }:
                                    type = "nvarchar(10)"; // MERGE's $action: INSERT, UPDATE or DELETE
                                    nullable = false;
                                    break;
                                case ColumnReferenceExpression column when ResolveColumn(column, out var t, out var n):
                                    type = t;
                                    nullable = n;
                                    break;
                                case ColumnReferenceExpression column:
                                    derivedColumn = DerivedOf(column);
                                    break;
                                case CastCall cast:
                                    type = TypeText(cast.DataType);
                                    fromCast = true;
                                    break;
                                case ConvertCall convert:
                                    type = TypeText(convert.DataType);
                                    fromCast = true;
                                    break;
                            }
                        }

                        result.Columns.Add(new ResultColumn(name ?? "", type, nullable, name is null ? _context.Text(scalar.Expression) : null, derivedColumn?.Type, derivedColumn?.Nullable, fromCast));
                        break;
                }
            }
        }

        // ---- name resolution ----------------------------------------------------------------

        private Scope Push()
        {
            var scope = new Scope();
            _scopes.Add(scope);
            return scope;
        }

        private void Pop() => _scopes.RemoveAt(_scopes.Count - 1);

        private void RegisterFrom(Scope scope, FromClause? from)
        {
            if (from is not null)
            {
                foreach (var reference in from.TableReferences)
                {
                    Register(scope, reference, false);
                }
            }
        }

        private void Register(Scope scope, TableReference reference, bool nullable)
        {
            switch (reference)
            {
                case QualifiedJoin join:
                    Register(scope, join.FirstTableReference, nullable || join.QualifiedJoinType is QualifiedJoinType.RightOuter or QualifiedJoinType.FullOuter);
                    Register(scope, join.SecondTableReference, nullable || join.QualifiedJoinType is QualifiedJoinType.LeftOuter or QualifiedJoinType.FullOuter);
                    break;
                case UnqualifiedJoin join:
                    Register(scope, join.FirstTableReference, nullable);
                    Register(scope, join.SecondTableReference, nullable || join.UnqualifiedJoinType == UnqualifiedJoinType.OuterApply);
                    break;
                case JoinParenthesisTableReference parens:
                    Register(scope, parens.Join, nullable);
                    break;
                case NamedTableReference named:
                    var baseName = named.SchemaObject.BaseIdentifier.Value;
                    var entry = new Entry(SourceOf(named), nullable);
                    Add(scope, named.Alias?.Value ?? baseName, entry);
                    if (named.Alias is not null)
                    {
                        scope.Aliases[baseName] = entry;
                    }

                    break;
                case VariableTableReference variable:
                    var variableName = variable.Variable.Name;
                    Source source;
                    if (_context.IsLocalTable(variableName))
                    {
                        source = new Source(null, null, variableName);
                    }
                    else
                    {
                        _context.Result.TableParameters.Add(variableName);
                        source = Source.Unknown;
                    }

                    Add(scope, variable.Alias?.Value ?? variableName, new Entry(source, nullable));
                    break;
                case OpenJsonTableReference openJson when Unwrap(openJson.Variable) is VariableReference jsonVariable:
                    var use = new JsonUse(jsonVariable.Name, openJson.SchemaDeclarationItems.Count > 0, EquatableArray<JsonColumn>.From(
                        openJson.SchemaDeclarationItems.Select(i => new JsonColumn(
                            i.ColumnDefinition.ColumnIdentifier.Value,
                            TypeText(i.ColumnDefinition.DataType),
                            (i.Mapping as StringLiteral)?.Value,
                            i is SchemaDeclarationItemOpenjson { AsJson: true }))),
                        openJson.RowPattern is null ? null : (openJson.RowPattern as StringLiteral)?.Value ?? "?",
                        _context.Result.JsonUses.Count);
                    if (_quiet == 0)
                    {
                        _context.Result.JsonUses.Add(use);
                        _jsonArguments.Add((VariableReference)Unwrap(openJson.Variable)!);
                    }

                    Add(scope, openJson.Alias?.Value ?? "", new Entry(Source.Unknown, nullable, use));
                    break;
                case QueryDerivedTable derived:
                    var columns = DerivedColumnsOf(derived.QueryExpression);
                    if (columns is not null && derived.Columns.Count > 0)
                    {
                        columns = derived.Columns.Count == columns.Count
                            ? columns.Select((c, i) => c with { Name = derived.Columns[i].Value }).ToList()
                            : null;
                    }

                    Add(scope, derived.Alias?.Value ?? "", new Entry(Source.Unknown, nullable, derived: columns));
                    break;
                case TableReferenceWithAlias aliased:
                    Add(scope, aliased.Alias?.Value ?? "", new Entry(Source.Unknown, nullable));
                    break;
                default:
                    scope.Entries.Add(new Entry(Source.Unknown, nullable));
                    break;
            }
        }

        private Source SourceOf(NamedTableReference named)
        {
            var baseName = named.SchemaObject.BaseIdentifier.Value;
            if (named.SchemaObject.SchemaIdentifier is null && _ctes.Contains(baseName.TrimEnd(' ')))
            {
                return Source.Unknown;
            }

            if (baseName.StartsWith("#", StringComparison.Ordinal))
            {
                return _context.IsLocalTable(baseName) ? new Source(null, null, baseName) : Source.Unknown;
            }

            if (named.SchemaObject.ServerIdentifier is not null || named.SchemaObject.DatabaseIdentifier is not null)
            {
                return Source.Unknown; // another database: not in this metadata
            }

            var schema = named.SchemaObject.SchemaIdentifier?.Value ?? _context.Metadata.DefaultSchema;
            if (_context.TableExists(schema, baseName))
            {
                return new Source(schema, baseName, null);
            }

            Report($"{schema}.{baseName}", SqlDiagnostics.UnknownObject, $"{schema}.{baseName}", "table or view");
            return Source.Unknown;
        }

        private static void Add(Scope scope, string alias, Entry entry)
        {
            if (alias.Length > 0)
            {
                scope.Aliases[alias] = entry;
            }

            scope.Entries.Add(entry);
        }

        private Entry? ResolveTarget(Scope scope, TableReference target, string? alias)
        {
            switch (target)
            {
                case NamedTableReference named:
                    var baseName = named.SchemaObject.BaseIdentifier.Value;
                    if (named.SchemaObject.SchemaIdentifier is null && alias is null && Lookup(baseName) is { } existing)
                    {
                        return existing; // UPDATE i SET ... FROM dbo.Item AS i
                    }

                    // UPDATE dbo.Item SET ... FROM dbo.Item JOIN ...: the target is the FROM's dbo.Item.
                    var schema = named.SchemaObject.SchemaIdentifier?.Value ?? _context.Metadata.DefaultSchema;
                    if (alias is null && named.Alias is null && scope.Aliases.TryGetValue(baseName, out var same)
                        && same.Source.IsKnown && Same(same.Source.Schema, schema) && Same(same.Source.Table, baseName))
                    {
                        return same;
                    }

                    var entry = new Entry(SourceOf(named), false);
                    Add(scope, alias ?? named.Alias?.Value ?? baseName, entry);
                    scope.Aliases[baseName] = entry;
                    return entry;
                case VariableTableReference:
                    Register(scope, target, false);
                    return scope.Entries[scope.Entries.Count - 1];
                default:
                    return null;
            }
        }

        private Entry? Lookup(string alias)
        {
            for (var i = _scopes.Count - 1; i >= 0; i--)
            {
                if (_scopes[i].Aliases.TryGetValue(alias, out var entry))
                {
                    return entry;
                }
            }

            return null;
        }

        private bool ResolveColumn(ColumnReferenceExpression column, out string? type, out bool? nullable)
        {
            type = null;
            nullable = null;
            if (column.ColumnType != ColumnType.Regular || column.MultiPartIdentifier is null)
            {
                return false;
            }

            var identifiers = column.MultiPartIdentifier.Identifiers;
            var name = identifiers[identifiers.Count - 1].Value;
            Entry? entry;
            if (identifiers.Count >= 2)
            {
                var qualifier = identifiers[identifiers.Count - 2].Value;
                var pseudo = Same(qualifier, "inserted") ? _insertedNullable : Same(qualifier, "deleted") ? _deletedNullable : (bool?)null;
                entry = pseudo is { } pseudoNullable && _target is not null
                    ? (pseudoNullable ? new Entry(_target.Source, true) : _target)
                    : Lookup(qualifier);
                if (entry is null)
                {
                    Report("alias:" + qualifier, SqlDiagnostics.UnknownObject, qualifier, "alias or table");
                    return false;
                }
            }
            else if (!TryResolveUnqualified(name, out entry) || entry is null)
            {
                return false;
            }

            if (!entry.Source.IsKnown)
            {
                return false;
            }

            if (!_context.TryGetColumn(entry.Source, name, out type, out var columnNullable))
            {
                Report("column:" + name, SqlDiagnostics.UnknownObject, $"{entry.Source.Table ?? entry.Source.LocalTable}.{name}", "column");
                return false;
            }

            nullable = columnNullable || entry.Nullable;
            return true;
        }

        /// <summary>Innermost scope first; a scope with an unknown source may hold the column, so stop there.</summary>
        private bool TryResolveUnqualified(string name, out Entry? entry)
        {
            entry = null;
            for (var i = _scopes.Count - 1; i >= 0; i--)
            {
                var scope = _scopes[i];
                var matches = scope.Entries.Where(e => e.Source.IsKnown && _context.TryGetColumn(e.Source, name, out _, out _)).ToList();
                if (matches.Select(m => m.Source).Distinct().Count() > 1)
                {
                    Report("ambiguous:" + name, SqlDiagnostics.AmbiguousColumn, name);
                    return false;
                }

                if (matches.Count > 0)
                {
                    entry = matches[0];
                    return true;
                }

                if (scope.Entries.Any(e => !e.Source.IsKnown))
                {
                    return false;
                }
            }

            if (_scopes.Any(s => s.Entries.Count > 0))
            {
                Report("column:" + name, SqlDiagnostics.UnknownObject, name, "column");
            }

            return false;
        }
    }

    private static ScalarExpression? Unwrap(ScalarExpression? expression)
    {
        while (expression is ParenthesisExpression parens)
        {
            expression = parens.Expression;
        }

        return expression;
    }

    private static string? LastIdentifier(ColumnReferenceExpression column)
    {
        var identifiers = column.MultiPartIdentifier?.Identifiers;
        return identifiers is { Count: > 0 } ? identifiers[identifiers.Count - 1].Value : null;
    }

    /// <summary>
    /// A CAST's or CONVERT's string or binary type written without a length (<c>CAST(x AS varchar)</c>) with SQL Server's
    /// length for it there, 30 (in a column definition or DECLARE the same text is length 1).
    /// </summary>
    internal static string? WithCastLength(string? type) =>
        type is not null && type.IndexOf('(') < 0 && type.Trim().ToLowerInvariant() is "char" or "varchar" or "nchar" or "nvarchar" or "binary" or "varbinary"
            ? type.Trim() + "(30)"
            : type;

    internal static string? TypeText(DataTypeReference? type)
    {
        if (type is SqlDataTypeReference sql)
        {
            var name = sql.SqlDataTypeOption.ToString().ToLowerInvariant();
            return sql.Parameters.Count == 0 ? name : name + "(" + string.Join(",", sql.Parameters.Select(p => p.Value)) + ")";
        }

        return type?.Name?.BaseIdentifier?.Value;
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
