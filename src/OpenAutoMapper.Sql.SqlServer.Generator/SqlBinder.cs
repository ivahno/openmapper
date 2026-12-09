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
internal sealed record ResultColumn(string Name, string? StoreType, bool? Nullable, string? UnnamedExpression = null);

internal sealed record BoundError(string Id, EquatableArray<string> Arguments);

internal sealed record NamedText(string Name, string Text);

/// <summary>A variable reference in the SQL text ("@tenantId" at <see cref="Start"/>, <see cref="Length"/> characters).</summary>
internal sealed record VariableSpan(string Name, int Start, int Length);

/// <summary>
/// What a SqlSource&lt;T&gt; needs of its base query (ADR 0004 D3), recorded for every SQL text and reported only for a
/// source: why it isn't a single SELECT, the clauses at its top level that sort, page or redirect rows, where its CTE
/// list and its query are (offsets; <see cref="WithStart"/> is -1 without a WITH), its variable references, and with a
/// WITH: the CTE names to rename (<see cref="CteName"/>), the table names without a schema that aren't spelled exactly
/// as a CTE in scope (<see cref="UnqualifiedReferences"/>, as written, each once; OMSQL026), the CTEs and the table
/// references, qualified or not, whose names start with '#' (<see cref="HashNames"/>: "CTE" or "table reference", then
/// the name as written, each once; OMSQL026), and the CTEs whose names are equal to an earlier one's ignoring case
/// (<see cref="SameNameCtes"/>: the earlier name, then this one; OMSQL028).
/// </summary>
internal sealed record BaseQuery(string? Problem, EquatableArray<string> Clauses, int WithStart, int WithEnd, int SelectStart, int SelectEnd, EquatableArray<VariableSpan> Variables, EquatableArray<CteName> CteNames, EquatableArray<string> UnqualifiedReferences, EquatableArray<NamedText> HashNames, EquatableArray<NamedText> SameNameCtes);

/// <summary>
/// A CTE name in a base query's text: its definition, or a table reference to it (no schema). The hoisted WITH lists of
/// several bases share one statement, so the emitter gives each base's CTEs a prefix of their own; an unaliased reference
/// keeps its old name as the alias (<c>FROM priced</c> becomes <c>FROM oa…_priced AS priced</c>), so column qualifiers
/// stay valid. <see cref="Cte"/> is the index of the CTE in the WITH list; <see cref="Name"/> is that CTE's name as
/// defined, without trailing spaces, the same at every occurrence; <see cref="Quote"/> is the occurrence's '[', '"' or '\0'.
/// </summary>
internal sealed record CteName(int Start, int Length, int Cte, string Name, char Quote, bool KeepAsAlias);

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
    BaseQuery? Base = null)
{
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
            r.Base);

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
    /// The batch as a SqlSource's base (ADR 0004 D3): OData wraps it as a derived table, so it must be one SELECT, and its
    /// top level must neither sort, page nor redirect rows. A WITH is hoisted: its CTE list goes before the composed
    /// SELECT (SQL Server can't nest a CTE in a derived table). Offsets cut the SQL text where ScriptDom found each part,
    /// so the text it leaves outside them must be whitespace, comments and ';' (<see cref="TextOutside"/>).
    /// </summary>
    private static BaseQuery ReadBase(string sql, List<TSqlStatement> topLevel)
    {
        var none = EquatableArray<string>.Empty;
        if (topLevel.Count != 1 || topLevel[0] is not SelectStatement select)
        {
            return new BaseQuery(topLevel.Count == 1 ? "its statement is not a SELECT" : $"it has {topLevel.Count} statements", none, -1, -1, -1, -1, EquatableArray<VariableSpan>.Empty, EquatableArray<CteName>.Empty, EquatableArray<string>.Empty, EquatableArray<NamedText>.Empty, EquatableArray<NamedText>.Empty);
        }

        var ctes = select.WithCtesAndXmlNamespaces?.CommonTableExpressions;
        if (select.WithCtesAndXmlNamespaces?.XmlNamespaces is not null)
        {
            return new BaseQuery("WITH XMLNAMESPACES can't be moved before the SELECT that OData composes", none, -1, -1, -1, -1, EquatableArray<VariableSpan>.Empty, EquatableArray<CteName>.Empty, EquatableArray<string>.Empty, EquatableArray<NamedText>.Empty, EquatableArray<NamedText>.Empty);
        }

        var query = select.QueryExpression;
        var clauses = new List<string>();
        if (query is QuerySpecification { TopRowFilter: not null })
        {
            clauses.Add("TOP");
        }

        if (query.OrderByClause is not null)
        {
            clauses.Add("ORDER BY");
        }

        if (query.OffsetClause is not null)
        {
            clauses.Add("OFFSET/FETCH");
        }

        if (select.Into is not null)
        {
            clauses.Add("INTO");
        }

        if (query.ForClause is not null)
        {
            clauses.Add("FOR");
        }

        if (select.OptimizerHints.Count > 0)
        {
            clauses.Add("OPTION");
        }

        var variables = new VariableCollector();
        select.Accept(variables);
        var (withStart, withEnd) = ctes is { Count: > 0 }
            ? (ctes[0].StartOffset, ctes[ctes.Count - 1].StartOffset + ctes[ctes.Count - 1].FragmentLength)
            : (-1, -1);
        var cteNames = new List<CteName>();
        var unqualified = new List<(int Start, string Name)>();
        var hashNames = new List<(int Start, NamedText Name)>();
        var sameName = new List<NamedText>();
        if (ctes is { Count: > 0 })
        {
            // SQL Server compares names under the database's collation, which no build-time folding reproduces (security
            // review rounds 3 and 4: æ/ae, kana, small capitals, ignorable characters, Hungarian contractions). So the rule
            // depends on no collation: a table name without a schema is renamed with a CTE only when it is spelled exactly
            // as that CTE (ordinal; SQL Server ignores trailing spaces), which binds to it under every collation, and any
            // other one fails the build (OMSQL026). A schema-qualified name binds to a CTE only when its last part starts
            // with '#': SQL Server ignores the server, database and schema in front of a temporary object's name, so
            // tempdb..#x, dbo.#x and .#x bind to a CTE named #x (round 5, the only such first character in a sweep of the
            // BMP, under every collation tried). So a CTE whose name starts with '#', and a table reference whose last part
            // does, qualified or not, fail the build too (OMSQL026); every other qualified name never binds to a CTE. A CTE
            // sees itself (recursion) and the CTEs before it, the query all of them (F2). Two CTEs equal ignoring case are
            // OMSQL028: the database refuses them (Msg 239) under a case-insensitive collation, and they are a trap under
            // the others.
            var names = ctes.Select(c => c.ExpressionName.Value.TrimEnd(' ')).ToList();
            for (var i = 0; i < ctes.Count; i++)
            {
                cteNames.Add(Name(ctes[i].ExpressionName, i, names[i], keepAsAlias: false));
                if (StartsWithHash(names[i]))
                {
                    hashNames.Add((ctes[i].ExpressionName.StartOffset, new NamedText("CTE", ctes[i].ExpressionName.Value)));
                }

                var earlier = names.FindIndex(0, i, n => string.Equals(n, names[i], StringComparison.OrdinalIgnoreCase));
                if (earlier >= 0)
                {
                    sameName.Add(new NamedText(ctes[earlier].ExpressionName.Value, ctes[i].ExpressionName.Value));
                }
            }

            for (var i = 0; i <= ctes.Count; i++)
            {
                var references = new CteReferences(sql, names, inScope: Math.Min(i + 1, ctes.Count));
                (i < ctes.Count ? (TSqlFragment)ctes[i].QueryExpression : query).Accept(references);
                cteNames.AddRange(references.Found.Select(r => Name(r.Name.BaseIdentifier, r.Cte, names[r.Cte], keepAsAlias: r.Unaliased)));
                unqualified.AddRange(references.Unqualified);
                hashNames.AddRange(references.Hashed.Select(h => (h.Start, new NamedText("table reference", h.Text))));
            }
        }

        // A top-level clause is OMSQL024 already (OPTION, too, lies outside the query).
        var (selectStart, selectEnd) = (query.StartOffset, query.StartOffset + query.FragmentLength);
        var outside = clauses.Count == 0 ? TextOutside(sql, select, withStart, withEnd, selectStart, selectEnd) : null;
        var problem = outside is null
            ? null
            : $"the SQL Server parser leaves '{outside}' outside its query, so the query OData composes would lose it; give the table in front of it an alias (FROM dbo.t FOR SYSTEM_TIME ALL AS t), or move it into a CTE or a derived table";
        return new BaseQuery(problem, EquatableArray<string>.From(clauses), withStart, withEnd, selectStart, selectEnd,
            EquatableArray<VariableSpan>.From(variables.Spans), EquatableArray<CteName>.From(cteNames.OrderBy(n => n.Start)),
            EquatableArray<string>.From(unqualified.OrderBy(u => u.Start).Select(u => u.Name).Distinct(StringComparer.Ordinal)),
            EquatableArray<NamedText>.From(hashNames.OrderBy(h => h.Start).Select(h => h.Name).Distinct()), EquatableArray<NamedText>.From(sameName));

        static CteName Name(Identifier identifier, int cte, string name, bool keepAsAlias) =>
            new(identifier.StartOffset, identifier.FragmentLength, cte, name,
                identifier.QuoteType switch { QuoteType.SquareBracket => '[', QuoteType.DoubleQuote => '"', _ => '\0' }, keepAsAlias);
    }

    /// <summary>
    /// The text that ScriptDom leaves outside the parts of a base that are cut out of it (its WITH list and its query),
    /// from the first token that is not whitespace, a comment, ';' or the WITH keyword in front of the list, to the last
    /// such token after it; null if there is none. An extent may end early: before a trailing FOR SYSTEM_TIME clause of
    /// an unaliased table, or before the last ')' of FOR SYSTEM_TIME CONTAINED IN (…) (security review round 5), and the
    /// composed query would lose what the cut leaves out (a wider result, or Msg 102).
    /// </summary>
    private static string? TextOutside(string sql, SelectStatement select, int withStart, int withEnd, int selectStart, int selectEnd)
    {
        var tokens = select.ScriptTokenStream;
        var withKeyword = withStart >= 0;
        int first = -1, last = -1;
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Offset >= selectStart && token.Offset < selectEnd || token.Offset >= withStart && token.Offset < withEnd)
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

            if (token.TokenType == TSqlTokenType.With && withKeyword && token.Offset < withStart)
            {
                withKeyword = false;
                continue;
            }

            first = first < 0 ? i : first;
            last = i;
        }

        return first < 0 ? null : sql.Substring(tokens[first].Offset, tokens[last].Offset + (tokens[last].Text ?? "").Length - tokens[first].Offset);
    }

    /// <summary>A temporary object's name: SQL Server ignores the server, database and schema in front of it.</summary>
    private static bool StartsWithHash(string name) => name.Length > 0 && name[0] == '#';

    /// <summary>
    /// The table names of one query block that start with '#', qualified or not (<see cref="Hashed"/>, as written), and of
    /// the others without a schema: those spelled exactly as one of the first <paramref name="inScope"/> CTEs, trailing
    /// spaces aside (<see cref="Found"/>), and every other one (<see cref="Unqualified"/>), a table-valued function's and
    /// a full-text, semantic or change table's included.
    /// </summary>
    private sealed class CteReferences(string sql, List<string> ctes, int inScope) : TSqlFragmentVisitor
    {
        public List<(SchemaObjectName Name, int Cte, bool Unaliased)> Found { get; } = new();

        public List<(int Start, string Name)> Unqualified { get; } = new();

        public List<(int Start, string Text)> Hashed { get; } = new();

        public override void Visit(NamedTableReference node)
        {
            var name = node.SchemaObject;
            if (Hash(name) || IsQualified(name))
            {
                return;
            }

            var reference = name.BaseIdentifier.Value.TrimEnd(' ');
            var cte = ctes.FindIndex(0, inScope, c => string.Equals(c, reference, StringComparison.Ordinal));
            if (cte >= 0)
            {
                Found.Add((name, cte, node.Alias is null));
            }
            else
            {
                Unqualified.Add((name.StartOffset, name.BaseIdentifier.Value));
            }
        }

        public override void Visit(SchemaObjectFunctionTableReference node) => Refuse(node.SchemaObject);

        public override void Visit(FullTextTableReference node) => Refuse(node.TableName);

        public override void Visit(SemanticTableReference node) => Refuse(node.TableName);

        public override void Visit(ChangeTableChangesTableReference node) => Refuse(node.Target);

        public override void Visit(ChangeTableVersionTableReference node) => Refuse(node.Target);

        private void Refuse(SchemaObjectName? name)
        {
            if (name is not null && !Hash(name) && !IsQualified(name))
            {
                Unqualified.Add((name.StartOffset, name.BaseIdentifier.Value));
            }
        }

        // A name whose last part starts with '#', qualified or not: SQL Server ignores what is in front of it, so it may
        // bind to a CTE whatever its qualifiers (tempdb..#x, dbo.#x, .#x). Refused, and neither renamed nor OMSQL026's other
        // message, whose advice (qualify it) would not help.
        private bool Hash(SchemaObjectName name)
        {
            if (!StartsWithHash(name.BaseIdentifier.Value))
            {
                return false;
            }

            Hashed.Add((name.StartOffset, sql.Substring(name.StartOffset, name.FragmentLength)));
            return true;
        }

        // ..Item (an empty schema) counts: SQL Server binds it to the table in the default schema, never to a CTE. Not so a
        // name whose last part starts with '#' (Hash, checked first): SQL Server ignores its qualifiers.
        private static bool IsQualified(SchemaObjectName name) =>
            name.SchemaIdentifier is not null || name.DatabaseIdentifier is not null || name.ServerIdentifier is not null;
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
        public Entry(Source source, bool nullable)
        {
            Source = source;
            Nullable = nullable;
        }

        public Source Source { get; }

        /// <summary>The outer side of an outer join (or OUTER APPLY): its columns can be null.</summary>
        public bool Nullable { get; }
    }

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
        private readonly HashSet<string> _ctes = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<Scope> _scopes = new();
        private Entry? _target;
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
            if (_isResult && ReferenceEquals(node, _resultQuery))
            {
                CollectResult(node.SelectElements, _resultIsUnion);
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
            BindInsert(node.Columns, node.InsertSource);
            base.ExplicitVisit(node);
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
                && Unwrap(valueSide) is VariableReference variable
                && ResolveColumn(column, out var type, out _)
                && type is not null)
            {
                _context.AddBinding(variable.Name, variableLength ? VariableLength(type) : type);
            }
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
                _context.Report("column:" + name, SqlDiagnostics.UnknownObject, $"{_target.Source.Table ?? _target.Source.LocalTable}.{name}", "column");
            }
            else if (type is not null && Unwrap(value) is VariableReference variable)
            {
                _context.AddBinding(variable.Name, type);
            }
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
                                case CastCall cast:
                                    type = TypeText(cast.DataType);
                                    break;
                                case ConvertCall convert:
                                    type = TypeText(convert.DataType);
                                    break;
                            }
                        }

                        result.Columns.Add(new ResultColumn(name ?? "", type, nullable, name is null ? _context.Text(scalar.Expression) : null));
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

            _context.Report($"{schema}.{baseName}", SqlDiagnostics.UnknownObject, $"{schema}.{baseName}", "table or view");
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
                    _context.Report("alias:" + qualifier, SqlDiagnostics.UnknownObject, qualifier, "alias or table");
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
                _context.Report("column:" + name, SqlDiagnostics.UnknownObject, $"{entry.Source.Table ?? entry.Source.LocalTable}.{name}", "column");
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
                    _context.Report("ambiguous:" + name, SqlDiagnostics.AmbiguousColumn, name);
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
                _context.Report("column:" + name, SqlDiagnostics.UnknownObject, name, "column");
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
