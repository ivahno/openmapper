using System.Globalization;
using OpenAutoMapper.OData.Language;
using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.OData.Composition;

/// <summary>The statements of one round trip and how to read their result sets.</summary>
internal sealed class ComposedBatch
{
    public required List<ComposedStatement> Statements { get; init; }

    public required ParameterScope BatchScope { get; init; }

    public bool HasCount { get; init; }

    public bool HasPage { get; init; }

    /// <summary>Children statements in result order: nested expansions before the expansions that contain them.</summary>
    public required List<(ExpandNode Node, ChildLayout Layout)> Children { get; init; }

    public required ExpandNode[] RootNodes { get; init; }

    public required RowLayout Page { get; init; }

    /// <summary>Rows to return; the page statement fetches one more when a next page may exist.</summary>
    public int Take { get; init; }
}

/// <summary>
/// Composes the statements of one request around the build-time-checked base queries (ADR 0004 D3):
/// <c>SELECT &lt;selected&gt; FROM (&lt;base&gt;) AS q WHERE &lt;filter&gt; ORDER BY &lt;keys, stable key&gt; &lt;paging&gt;</c>,
/// plus, in the same round trip, the count and the children of each <c>$expand</c> (restricted to the parent page's
/// keys by a subquery over the same composed page; nested paging by <c>ROW_NUMBER() OVER (PARTITION BY child key)</c>).
/// Identifiers come only from generated metadata and composer-made aliases; every client value is a typed parameter.
/// A hoisted <c>WITH</c> of a base is written at the start of each statement that uses the base.
/// </summary>
internal sealed class SqlComposer
{
    private const string RowNumber = "oa_rn";
    private const string RowCount = "oa_cnt";

    /// <summary>Parameters per round trip, on both providers: SQL Server refuses a command with more than 2,100.</summary>
    internal const int MaxParameters = 2000;

    private const string NotComposable = "This endpoint can't compose this request; the service's log has the details.";

    // Both dialects escape LIKE patterns with '!': no string literal mode reads it differently ('\\' would escape the
    // closing quote under PostgreSQL's standard_conforming_strings=off).
    private const string LikeEscape = " ESCAPE '!'";

    private readonly ODataQueryPlan _plan;
    private readonly SqlSource _root;
    private readonly ISqlDialect _d;
    private readonly IReadOnlyDictionary<(string Type, string Navigation), Expansion> _expansions;
    private readonly Dictionary<Scope, (string Alias, SqlSource? Source)> _bindings = [];
    private readonly Dictionary<LiteralExpr, SqlParam> _literals = [];
    private readonly Dictionary<PLike, SqlParam> _patterns = [];
    private readonly Dictionary<Expr, Pred> _lowered = [];
    private readonly Pred? _filter;
    private readonly ExpandNode[] _nodes;
    private List<SqlSource>? _statementSources;
    private SqlParam? _parentTake;
    private SqlParam? _skip;
    private SqlParam? _rowCap;
    private int _lambdaDepth;
    private int _nextNodeId;
    private int _composedLength;
    private readonly List<ParameterScope> _scopes = [];
    private CancellationToken _cancellationToken;

    public SqlComposer(ODataQueryPlan plan, SqlSource root, IReadOnlyDictionary<(string Type, string Navigation), Expansion> expansions)
    {
        _plan = plan;
        _root = root;
        _d = root.Dialect;
        _expansions = expansions;
        _bindings[plan.Root] = (plan.Apply is null ? "q" : "b", root);
        if (plan.Apply is { } a)
        {
            _bindings[a.Output] = ("q", null);
        }

        Pred? filter = plan.Filter is null ? null : Lower(plan.Filter);
        if (plan.Key is { } key)
        {
            // Lookup by key: the key comparison joins the (null-lowered) filter.
            var keyMember = plan.EntityType.Members[plan.EntityType.Key[0]];
            var keyPred = new PCompare(new VMember(plan.Root, keyMember, false), CmpOp.Eq, new VLiteral(new LiteralExpr(key)));
            filter = filter is null ? keyPred : new PAnd([keyPred, filter]);
        }

        _filter = filter;
        _nodes = BuildNodes(plan.Expand, plan.EntityType, null);
    }

    private ExpandNode[] BuildNodes(ExpandSpec[] specs, ODataEntityType declaring, ExpandNode? parent)
    {
        var nodes = new ExpandNode[specs.Length];
        for (var i = 0; i < specs.Length; i++)
        {
            var node = new ExpandNode(specs[i], ExpansionFor(declaring, specs[i].Navigation), parent, ++_nextNodeId);
            _bindings[specs[i].Scope] = (node.Alias, node.Expansion.Child);
            node.Children = BuildNodes(specs[i].Expand, specs[i].Scope.Entity!, node);
            nodes[i] = node;
        }

        return nodes;
    }

    /// <summary>
    /// Composes count + children + page for one request, for one round trip. Stops with a 400 as soon as the SQL passes
    /// <see cref="ODataLimits.MaxSqlLength"/>, and between statements when <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    public ComposedBatch Compose(int take, bool fetchOneMore, CancellationToken cancellationToken = default)
    {
        _cancellationToken = cancellationToken;
        _composedLength = 0;
        _scopes.Clear();
        var batchScope = _d.CreateBatchScope();
        var statements = new List<ComposedStatement>();
        var wantCount = _plan.Count || _plan.Kind == ODataRequestKind.Count;
        if (wantCount)
        {
            statements.Add(Statement(batchScope, CountStatement));
        }

        var hasPage = _plan.Kind != ODataRequestKind.Count && take > 0;
        var children = new List<(ExpandNode, ChildLayout)>();
        RowLayout page = new([], [], []);
        if (hasPage)
        {
            _parentTake = new SqlParam(SqlValue.Of(take));
            _skip = _plan.Skip > 0 ? new SqlParam(SqlValue.Of(_plan.Skip)) : null;
            _rowCap = new SqlParam(SqlValue.Of((long)_plan.Limits.MaxResponseRows + 1));
            foreach (var node in PostOrder(_nodes))
            {
                ChildLayout layout = null!;
                statements.Add(Statement(batchScope, w => layout = ChildrenStatement(w, node)));
                children.Add((node, layout));
            }

            var fetch = fetchOneMore ? new SqlParam(SqlValue.Of(take + 1)) : _parentTake;
            statements.Add(Statement(batchScope, w => page = PageStatement(w, fetch)));
        }

        return new ComposedBatch
        {
            Statements = statements,
            BatchScope = batchScope,
            HasCount = wantCount,
            HasPage = hasPage,
            Children = children,
            RootNodes = _nodes,
            Page = page,
            Take = take,
        };
    }

    private static IEnumerable<ExpandNode> PostOrder(ExpandNode[] nodes)
    {
        foreach (var node in nodes)
        {
            foreach (var child in PostOrder(node.Children))
            {
                yield return child;
            }

            yield return node;
        }
    }

    private ComposedStatement Statement(ParameterScope batchScope, Action<SqlWriter> write)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        var scope = _d.CreateStatementScope(batchScope);

        // The base query's own parameters take the first numbers ($1…) or their own names (@tenantId) in every statement.
        foreach (var p in _root.Parameters)
        {
            scope.Placeholder(p);
        }

        _statementSources = [];
        var body = new SqlWriter(_d, scope);
        write(body);
        var withs = HoistedWith(_statementSources);
        _statementSources = null;
        if (withs.Count == 0)
        {
            return Finished(body.ToString(), scope);
        }

        var head = new SqlWriter(_d, scope);
        head.Append("WITH ");
        for (var i = 0; i < withs.Count; i++)
        {
            if (i > 0)
            {
                head.Append(",\n");
            }

            head.Template(withs[i].Description.With!, withs[i].Parameters);
        }

        head.Append('\n').Append(body.ToString());
        return Finished(head.ToString(), scope);
    }

    private ComposedStatement Finished(string sql, ParameterScope scope)
    {
        _composedLength += sql.Length;
        CheckLength(null);

        // SQL Server's statements share the batch's scope; PostgreSQL's each have their own (and repeat the base's).
        if (!_scopes.Exists(x => ReferenceEquals(x, scope)))
        {
            _scopes.Add(scope);
        }

        if (_scopes.Sum(x => x.Parameters.Count) > MaxParameters)
        {
            throw ODataException.BadRequest("LimitExceeded",
                $"The request needs more than {MaxParameters.ToString(CultureInfo.InvariantCulture)} parameters (one per literal, per statement on PostgreSQL); use fewer values.");
        }

        return new ComposedStatement(sql, scope);
    }

    /// <summary>
    /// The SQL of the round trip so far (finished statements and the one being written) must stay within
    /// <see cref="ODataLimits.MaxSqlLength"/>. Checked as predicates and values are written, so no input makes the text
    /// grow far past the limit before the request is refused.
    /// </summary>
    private void CheckLength(SqlWriter? w)
    {
        var max = _plan.Limits.MaxSqlLength;
        if (_composedLength + (w?.Sb.Length ?? 0) > max)
        {
            throw ODataException.BadRequest("LimitExceeded",
                $"The request needs more than {max.ToString(CultureInfo.InvariantCulture)} characters of SQL (MaxSqlLength); simplify $filter, $apply or $expand.");
        }
    }

    /// <summary>
    /// The hoisted WITH lists the statement needs. The same base (same description and parameter values) is written
    /// once; two different lists would need their CTE names checked against each other, so they are refused.
    /// </summary>
    private static List<SqlSource> HoistedWith(List<SqlSource> sources)
    {
        var result = new List<SqlSource>();
        foreach (var s in sources)
        {
            if (s.Description.With is not { } with || result.Contains(s))
            {
                continue;
            }

            var same = result.Find(r => ReferenceEquals(r.Description.With, with)
                && (with.Slots.Length == 0 || ReferenceEquals(r.Parameters, s.Parameters)));
            if (same is not null)
            {
                continue;
            }

            if (result.Count > 0)
            {
                // The base queries' names are the application's internals: the client gets a generic message, and the
                // service's log the details (hosting logs the inner exception's message).
                throw new ODataException(501, "NotImplemented", NotComposable, null, new InvalidOperationException(
                    $"{result[0].Description.Name} and {s.Description.Name} both start with WITH (common table expressions), and one statement can hold one hoisted WITH list; this request needs both. Write one of the base queries without WITH."));
            }

            result.Add(s);
        }

        return result;
    }

    private void AppendBase(SqlWriter w, SqlSource source)
    {
        _statementSources?.Add(source);
        w.Append("(\n").Template(source.Description.Sql, source.Parameters).Append("\n)");
        CheckLength(w);
    }

    private Expansion ExpansionFor(ODataEntityType declaring, ODataNavigation nav) =>
        _expansions.TryGetValue((declaring.FullName, nav.Name), out var e) ? e
        : throw new ODataException(501, "NotImplemented", $"Navigation '{nav.Name}' has no child source on this endpoint.", nav.Name);

    // ---------------- statements ----------------

    private void CountStatement(SqlWriter w)
    {
        w.Append("SELECT ");
        _d.AppendAggregate(w, AggregateKind.Count, ValueKind.Int64, null);
        w.Append(" FROM ");
        AppendRelation(w);
        AppendWhere(w, _filter);
    }

    private RowLayout PageStatement(SqlWriter w, SqlParam fetch)
    {
        var output = _plan.Output;
        var ordinals = Enumerable.Repeat(-1, output.Members.Length).ToArray();
        w.Append("SELECT ");
        var n = 0;
        var apply = new List<(ODataMember, int, bool)>();
        foreach (var m in _plan.Select)
        {
            if (n > 0)
            {
                w.Append(", ");
            }

            AppendColumn(w, output, m);
            if (_plan.Apply is not null)
            {
                apply.Add((m, n, m.Enum is not null && IsText(Col(output, m).StoreType)));
            }

            ordinals[m.Index] = n++;
        }

        var parentKeys = new int[_nodes.Length];
        for (var i = 0; i < _nodes.Length; i++)
        {
            var key = _nodes[i].Expansion.ParentKey;
            if (ordinals[key.Index] >= 0)
            {
                parentKeys[i] = ordinals[key.Index];
                continue;
            }

            if (n > 0)
            {
                w.Append(", ");
            }

            AppendColumn(w, output, key);
            ordinals[key.Index] = n;   // read by the writer only when selected; the mask is rebuilt below
            parentKeys[i] = n++;
        }

        if (n == 0)
        {
            throw ODataException.BadRequest("InvalidSelect", "$select selects nothing.", "$select");
        }

        // Members selected only as expansion keys are not written.
        var written = Enumerable.Repeat(-1, output.Members.Length).ToArray();
        foreach (var m in _plan.Select)
        {
            written[m.Index] = ordinals[m.Index];
        }

        w.Append(" FROM ");
        AppendRelation(w);
        AppendWhere(w, _filter);
        AppendOrderBy(w, "q", output, _plan.OrderBy, StableKey());
        _d.AppendPaging(w, fetch, _skip);
        return new RowLayout(written, parentKeys, [.. apply]);
    }

    /// <summary>The children of one expansion for the whole page, numbered per parent (collections).</summary>
    private ChildLayout ChildrenStatement(SqlWriter w, ExpandNode node)
    {
        var spec = node.Spec;
        var expansion = node.Expansion;
        CheckSession(expansion.Child);
        var scope = spec.Scope;
        var ordinals = Enumerable.Repeat(-1, scope.Members.Length).ToArray();
        var alias = node.IsCollection ? node.PageAlias : node.Alias;
        w.Append("SELECT ");
        var n = 0;
        foreach (var m in spec.Select)
        {
            if (n > 0)
            {
                w.Append(", ");
            }

            w.Column(alias, Col(scope, m).Column);
            ordinals[m.Index] = n++;
        }

        int Ordinal(ODataMember m)
        {
            if (ordinals[m.Index] >= 0)
            {
                return ordinals[m.Index];
            }

            if (n > 0)
            {
                w.Append(", ");
            }

            w.Column(alias, Col(scope, m).Column);
            return n++;
        }

        var written = (int[])ordinals.Clone();
        var keyOrdinal = Ordinal(expansion.ChildKey);
        var nestedKeys = node.Children.Select(c => Ordinal(c.Expansion.ParentKey)).ToArray();
        if (!node.IsCollection)
        {
            w.Append(" FROM ");
            AppendBase(w, expansion.Child);
            w.Append(" AS ").Append(node.Alias).Append(" WHERE ").Column(node.Alias, Col(scope, expansion.ChildKey).Column).Append(" IN (");
            AppendParentKeys(w, node);
            w.Append(')');
            if (_d.PagingNeedsOrderBy)
            {
                w.Append(" ORDER BY (SELECT NULL)");
            }

            _d.AppendPaging(w, _rowCap!, null);   // no statement returns more rows than the response may hold, plus one
            return new ChildLayout(written, keyOrdinal, -1, -1, nestedKeys);
        }

        w.Append(", ").Column(alias, RowNumber);
        var rowNumberOrdinal = n++;
        var countOrdinal = -1;
        if (spec.Count)
        {
            w.Append(", ").Column(alias, RowCount);
            countOrdinal = n++;
        }

        // The nested page; with $count the first row of each parent also comes back, to carry the count when the
        // nested $skip/$top leave no row for that parent.
        var needed = spec.Select.Append(expansion.ChildKey).Concat(node.Children.Select(c => c.Expansion.ParentKey)).Distinct().ToArray();
        w.Append(" FROM (");
        AppendChildRows(w, node, needed, spec.Count);
        w.Append(") AS ").Append(alias).Append(" WHERE ");
        if (spec.Count)
        {
            w.Append('(');
        }

        AppendNestedPageCondition(w, node);
        if (spec.Count)
        {
            w.Append(" OR ").Column(alias, RowNumber).Append(" = 1)");
        }

        w.Append(" ORDER BY ").Column(alias, Col(scope, expansion.ChildKey).Column).Append(", ").Column(alias, RowNumber);
        _d.AppendPaging(w, _rowCap!, null);
        return new ChildLayout(written, keyOrdinal, rowNumberOrdinal, countOrdinal, nestedKeys);
    }

    /// <summary>
    /// <c>SELECT cols, ROW_NUMBER() OVER (PARTITION BY child key ORDER BY …) [, COUNT(*) OVER (…)] FROM (child base) AS cN
    /// WHERE cN.key IN (parent page keys) [AND nested filter]</c>.
    /// </summary>
    private void AppendChildRows(SqlWriter w, ExpandNode node, ODataMember[] columns, bool count)
    {
        var spec = node.Spec;
        var expansion = node.Expansion;
        var scope = spec.Scope;
        var childKey = Col(scope, expansion.ChildKey).Column;
        w.Append("SELECT ");
        for (var i = 0; i < columns.Length; i++)
        {
            if (i > 0)
            {
                w.Append(", ");
            }

            w.Column(node.Alias, Col(scope, columns[i]).Column);
        }

        w.Append(", ROW_NUMBER() OVER (PARTITION BY ").Column(node.Alias, childKey);
        AppendOrderBy(w, node.Alias, scope, spec.OrderBy, scope.Entity!.Key.Select(k => scope.Members[k]).ToArray());
        w.Append(") AS ").Identifier(RowNumber);
        if (count)
        {
            w.Append(", ");
            _d.AppendAggregate(w, AggregateKind.Count, ValueKind.Int64, null);
            w.Append(" OVER (PARTITION BY ").Column(node.Alias, childKey).Append(") AS ").Identifier(RowCount);
        }

        w.Append(" FROM ");
        AppendBase(w, expansion.Child);
        w.Append(" AS ").Append(node.Alias).Append(" WHERE ").Column(node.Alias, childKey).Append(" IN (");
        AppendParentKeys(w, node);
        w.Append(')');
        if (spec.Filter is not null)
        {
            w.Append(" AND ");
            AppendPred(w, Lower(spec.Filter));
        }
    }

    private static void AppendNestedPageCondition(SqlWriter w, ExpandNode node)
    {
        var spec = node.Spec;
        node.UpToParam ??= new SqlParam(SqlValue.Of((long)spec.Skip + spec.Top));
        if (spec.Skip > 0)
        {
            node.SkipParam ??= new SqlParam(SqlValue.Of((long)spec.Skip));
            w.Column(node.PageAlias, RowNumber).Append(" > ").Param(node.SkipParam).Append(" AND ");
        }

        w.Column(node.PageAlias, RowNumber).Append(" <= ").Param(node.UpToParam);
    }

    /// <summary>The keys of the parent rows a node's children belong to: the composed parent page, or the parent expansion's rows.</summary>
    private void AppendParentKeys(SqlWriter w, ExpandNode node)
    {
        var parentKey = node.Expansion.ParentKey;
        if (node.Parent is not { } parent)
        {
            // The parent page, composed exactly as the page statement (same filter, order and paging), keys only.
            w.Append("SELECT ");
            AppendColumn(w, _plan.Output, parentKey);
            w.Append(" FROM ");
            AppendRelation(w);
            AppendWhere(w, _filter);
            AppendOrderBy(w, "q", _plan.Output, _plan.OrderBy, StableKey());
            _d.AppendPaging(w, _parentTake!, _skip);
            return;
        }

        var parentScope = parent.Spec.Scope;
        if (parent.IsCollection)
        {
            w.Append("SELECT ").Column(parent.PageAlias, Col(parentScope, parentKey).Column).Append(" FROM (");
            AppendChildRows(w, parent, new[] { parentKey, parent.Expansion.ChildKey }.Distinct().ToArray(), count: false);
            w.Append(") AS ").Append(parent.PageAlias).Append(" WHERE ");
            AppendNestedPageCondition(w, parent);
            return;
        }

        w.Append("SELECT ").Column(parent.Alias, Col(parentScope, parentKey).Column).Append(" FROM ");
        AppendBase(w, parent.Expansion.Child);
        w.Append(" AS ").Append(parent.Alias).Append(" WHERE ").Column(parent.Alias, Col(parentScope, parent.Expansion.ChildKey).Column).Append(" IN (");
        AppendParentKeys(w, parent);
        w.Append(')');
    }

    private void CheckSession(SqlSource child)
    {
        if (child.Session != _root.Session || child.Dialect != _root.Dialect)
        {
            throw new InvalidOperationException($"{child.Description.Name} must use the same session as {_root.Description.Name} (one round trip on one connection).");
        }
    }

    // ---------------- relation, where, order ----------------

    /// <summary><c>(base) AS q</c>, or the grouped relation of $apply. The newline guards a trailing -- comment in the base.</summary>
    private void AppendRelation(SqlWriter w)
    {
        if (_plan.Apply is not { } a)
        {
            AppendBase(w, _root);
            w.Append(" AS q");
            return;
        }

        w.Append("(SELECT ");
        var n = 0;
        for (var i = 0; i < a.GroupBy.Length; i++)
        {
            if (n++ > 0)
            {
                w.Append(", ");
            }

            w.Column("b", Col(_plan.Root, a.GroupBy[i]).Column).Append(" AS ").Identifier("g" + i.ToString(CultureInfo.InvariantCulture));
        }

        for (var i = 0; i < a.Aggregates.Length; i++)
        {
            if (n++ > 0)
            {
                w.Append(", ");
            }

            var agg = a.Aggregates[i];
            _d.AppendAggregate(w, agg.Kind, agg.Source?.Kind ?? ValueKind.Int64,
                agg.Source is null ? null : x => x.Column("b", Col(_plan.Root, agg.Source).Column));
            w.Append(" AS ").Identifier("a" + i.ToString(CultureInfo.InvariantCulture));
        }

        w.Append(" FROM ");
        AppendBase(w, _root);
        w.Append(" AS b");
        if (a.PreFilter is not null)
        {
            w.Append(" WHERE ");
            AppendPred(w, Lower(a.PreFilter));
        }

        for (var i = 0; i < a.GroupBy.Length; i++)
        {
            w.Append(i == 0 ? " GROUP BY " : ", ");
            w.Column("b", Col(_plan.Root, a.GroupBy[i]).Column);
        }

        w.Append(") AS q");
    }

    /// <summary>Lowered once per request, so a filter rendered in several statements binds the same parameters.</summary>
    private Pred Lower(Expr e)
    {
        if (!_lowered.TryGetValue(e, out var p))
        {
            _lowered[e] = p = NullSemantics.WhenTrue(e, IsNullable);
        }

        return p;
    }

    private void AppendWhere(SqlWriter w, Pred? filter)
    {
        if (filter is null)
        {
            return;
        }

        w.Append(" WHERE ");
        AppendPred(w, filter);
    }

    /// <summary>The paging tie-breaker: the entity key, or every grouping property of $apply.</summary>
    private ODataMember[] StableKey() =>
        _plan.Apply is { } a ? a.Output.Members.Take(a.GroupBy.Length).ToArray()
        : _plan.EntityType.Key.Select(k => _plan.Root.Members[k]).ToArray();

    private void AppendOrderBy(SqlWriter w, string alias, Scope scope, OrderKey[] keys, ODataMember[] stable)
    {
        var all = new List<OrderKey>(keys);
        foreach (var k in stable)
        {
            if (!all.Exists(x => x.Member == k))
            {
                all.Add(new OrderKey(k, false));
            }
        }

        if (all.Count == 0)
        {
            if (_d.PagingNeedsOrderBy)
            {
                w.Append(" ORDER BY (SELECT NULL)");
            }

            return;
        }

        for (var i = 0; i < all.Count; i++)
        {
            w.Append(i == 0 ? " ORDER BY " : ", ");
            w.Column(alias, Col(scope, all[i].Member).Column);
            if (all[i].Descending)
            {
                w.Append(" DESC");
            }

            _d.AppendNullOrdering(w.Sb, all[i].Descending, IsNullable(scope, all[i].Member));
        }
    }

    // ---------------- predicates ----------------

    private void AppendPred(SqlWriter w, Pred p)
    {
        CheckLength(w);
        switch (p)
        {
            case PConst c:
                w.Append(_d.Constant(c.Value));
                break;
            case PAnd a:
                w.Append('(');
                for (var i = 0; i < a.Items.Length; i++)
                {
                    if (i > 0)
                    {
                        w.Append(" AND ");
                    }

                    AppendPred(w, a.Items[i]);
                }

                w.Append(')');
                break;
            case POr o:
                w.Append('(');
                for (var i = 0; i < o.Items.Length; i++)
                {
                    if (i > 0)
                    {
                        w.Append(" OR ");
                    }

                    AppendPred(w, o.Items[i]);
                }

                w.Append(')');
                break;
            case PNot n:
                w.Append("NOT ");
                if (n.Inner is PAnd or POr)
                {
                    AppendPred(w, n.Inner);
                }
                else
                {
                    w.Append('(');
                    AppendPred(w, n.Inner);
                    w.Append(')');
                }

                break;
            case PIsNull isNull:
                AppendValue(w, isNull.Operand, null);
                w.Append(isNull.Negated ? " IS NOT NULL" : " IS NULL");
                break;
            case PCompare c:
                CheckEnumComparison(c);
                AppendValue(w, c.Left, c.Right);
                w.Append(c.Op switch { CmpOp.Eq => " = ", CmpOp.Ne => " <> ", CmpOp.Gt => " > ", CmpOp.Ge => " >= ", CmpOp.Lt => " < ", _ => " <= " });
                AppendValue(w, c.Right, c.Left);
                break;
            case PLike like:
            {
                AppendValue(w, like.Target, null);
                if (!_patterns.TryGetValue(like, out var pattern))
                {
                    var esc = _d.EscapeLike(like.Literal);
                    var text = like.Kind switch { LikeKind.Contains => "%" + esc + "%", LikeKind.StartsWith => esc + "%", _ => "%" + esc };
                    _patterns[like] = pattern = new SqlParam(SqlValue.Of(text), StoreTypeOf(like.Target));
                }

                w.Append(like.Negated ? " NOT LIKE " : " LIKE ").Param(pattern).Append(LikeEscape);
                break;
            }

            case PIn inList:
                AppendValue(w, inList.Target, null);
                w.Append(inList.Negated ? " NOT IN (" : " IN (");
                for (var i = 0; i < inList.Items.Length; i++)
                {
                    if (i > 0)
                    {
                        w.Append(", ");
                    }

                    AppendValue(w, inList.Items[i], inList.Target);
                }

                w.Append(')');
                break;
            case PExists x:
                AppendExists(w, x);
                break;
            default:
                throw new InvalidOperationException("Unexpected predicate " + p.GetType().Name);
        }
    }

    /// <summary>An enum stored as its names can only be compared for (in)equality; an enum stored as numbers orders by value.</summary>
    private void CheckEnumComparison(PCompare c)
    {
        var left = EnumColumn(c.Left);
        var right = EnumColumn(c.Right);
        if (left is null && right is null)
        {
            return;
        }

        if (left is { } l && right is { } r && l.Text != r.Text)
        {
            throw ODataException.NotSupported($"Comparing enum '{l.Member.Name}' with '{r.Member.Name}' when one is stored as text and the other as a number");
        }

        var text = left ?? right!;
        if (text.Value.Text && c.Op is not (CmpOp.Eq or CmpOp.Ne))
        {
            throw ODataException.NotSupported($"Ordering comparison on enum '{text.Value.Member.Name}', which is stored as text");
        }
    }

    private (ODataMember Member, bool Text)? EnumColumn(VExpr v) =>
        v is VMember { Member.Enum: not null } m ? (m.Member, IsText(Col(m.Scope, m.Member).StoreType)) : null;

    /// <summary>[NOT] EXISTS (SELECT 1 FROM (child base) AS lN WHERE lN.childKey = outer.parentKey AND …).</summary>
    private void AppendExists(SqlWriter w, PExists x)
    {
        var a = x.Source;
        var expansion = ExpansionFor(a.Outer.Entity!, a.Navigation);
        CheckSession(expansion.Child);
        var alias = "l" + (++_lambdaDepth).ToString(CultureInfo.InvariantCulture);
        _bindings[a.Lambda] = (alias, expansion.Child);
        if (x.Negated)
        {
            w.Append("NOT ");
        }

        w.Append("EXISTS (SELECT 1 FROM ");
        AppendBase(w, expansion.Child);
        w.Append(" AS ").Append(alias);
        w.Append(" WHERE ").Column(alias, Col(a.Lambda, expansion.ChildKey).Column).Append(" = ");
        AppendColumn(w, a.Outer, expansion.ParentKey);
        if (x.Where is not PConst { Value: true })
        {
            w.Append(" AND ");
            AppendPred(w, x.Where);
        }

        w.Append(')');
        _lambdaDepth--;
    }

    private void AppendValue(SqlWriter w, VExpr v, VExpr? peer)
    {
        CheckLength(w);
        switch (v)
        {
            case VMember m:
                AppendColumn(w, m.Scope, m.Member);
                break;
            case VLiteral l:
                w.Param(ParamFor(l.Literal, peer));
                break;
            case VFunc { Function: ScalarFunction.Round or ScalarFunction.Floor or ScalarFunction.Ceiling } f when ValueKinds.IsIntegral(f.Arguments[0].Kind):
                // An integer is already whole.
                w.Append('(');
                AppendValue(w, f.Arguments[0], null);
                w.Append(')');
                break;
            case VFunc f:
            {
                var args = new Action<SqlWriter>[f.Arguments.Length];
                for (var i = 0; i < args.Length; i++)
                {
                    var arg = f.Arguments[i];
                    var argPeer = i == 0 ? null : f.Arguments[0];   // indexof/concat literals take the first argument's type
                    args[i] = x => AppendValue(x, arg, argPeer is not null && argPeer.Kind == arg.Kind ? argPeer : null);
                }

                _d.AppendFunction(w, f.Function, f.Arguments.Length > 0 ? f.Arguments[0].Kind : ValueKind.DateTimeOffset, args);
                break;
            }

            case VArith a:
                if (a.Op == ArithOp.BitAnd && EnumColumn(a.Left) is { Text: true } flags)
                {
                    throw ODataException.NotSupported($"'has' on enum '{flags.Member.Name}', which is stored as text");
                }

                w.Append('(');
                if (a.Op == ArithOp.Negate)
                {
                    w.Append('-');
                    AppendValue(w, a.Left, null);
                }
                else
                {
                    AppendValue(w, a.Left, a.Right);
                    w.Append(a.Op switch
                    {
                        ArithOp.Add => " + ",
                        ArithOp.Sub => " - ",
                        ArithOp.Mul => " * ",
                        ArithOp.Div => " / ",
                        ArithOp.Mod => " % ",
                        _ => " & ",
                    });
                    AppendValue(w, a.Right!, a.Left);
                }

                w.Append(')');
                break;
            default:
                throw new InvalidOperationException("Unexpected value " + v.GetType().Name);
        }
    }

    /// <summary>
    /// A literal becomes one parameter, typed with the compared column's store type when the kinds match. An enum
    /// literal becomes the member's name for a column that stores names, and its number otherwise.
    /// </summary>
    private SqlParam ParamFor(LiteralExpr literal, VExpr? peer)
    {
        if (_literals.TryGetValue(literal, out var p))
        {
            return p;
        }

        var value = literal.Value!.Value;
        string? storeType = null;
        if (literal.EnumType is { } enumType)
        {
            if (peer is VMember { Member.Enum: { } peerEnum } pm && peerEnum.FullName == enumType.FullName)
            {
                storeType = NullIfEmpty(Col(pm.Scope, pm.Member).StoreType);
                if (IsText(storeType))
                {
                    var name = enumType.NameOf(value.I64)
                        ?? throw ODataException.BadRequest("InvalidLiteral", $"{enumType.FullName} member '{pm.Member.Name}' is stored as text, and {value.I64.ToString(CultureInfo.InvariantCulture)} is not a single member.");
                    value = SqlValue.Of(name);
                }
            }
        }
        else if (peer is not null && peer.Kind == value.Kind && peer is not VMember { Member.Enum: not null })
        {
            storeType = StoreTypeOf(peer);
        }

        p = new SqlParam(value, storeType);
        _literals[literal] = p;
        return p;
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    /// <summary>Whether a store type holds text (an enum stored as its member names). Unknown (empty) counts as a number.</summary>
    internal static bool IsText(string? storeType)
    {
        if (string.IsNullOrWhiteSpace(storeType))
        {
            return false;
        }

        var t = storeType.TrimStart().ToLowerInvariant();
        return t.StartsWith("char", StringComparison.Ordinal) || t.StartsWith("varchar", StringComparison.Ordinal)
            || t.StartsWith("nchar", StringComparison.Ordinal) || t.StartsWith("nvarchar", StringComparison.Ordinal)
            || t.StartsWith("text", StringComparison.Ordinal) || t.StartsWith("ntext", StringComparison.Ordinal)
            || t.StartsWith("character", StringComparison.Ordinal) || t is "citext" or "name";
    }

    private string? StoreTypeOf(VExpr v) => v switch
    {
        VMember m => NullIfEmpty(Col(m.Scope, m.Member).StoreType),
        VFunc { Function: ScalarFunction.ToLower or ScalarFunction.ToUpper or ScalarFunction.Trim or ScalarFunction.Substring } f => StoreTypeOf(f.Arguments[0]),
        _ => null,
    };

    private void AppendColumn(SqlWriter w, Scope scope, ODataMember m)
    {
        var alias = _bindings.TryGetValue(scope, out var b) ? b.Alias : throw new InvalidOperationException("Unbound scope");
        w.Column(alias, Col(scope, m).Column);
    }

    /// <summary>The SQL column of a member in a scope: a base column (found by its C# member name), or a $apply output alias.</summary>
    private (string Column, string? StoreType) Col(Scope scope, ODataMember m)
    {
        if (_plan.Apply is { } a && scope == a.Output)
        {
            if (m.Index < a.GroupBy.Length)
            {
                return ("g" + m.Index.ToString(CultureInfo.InvariantCulture), Col(_plan.Root, a.GroupBy[m.Index]).StoreType);
            }

            return ("a" + (m.Index - a.GroupBy.Length).ToString(CultureInfo.InvariantCulture), null);
        }

        var source = SourceOf(scope);
        var column = source.Description.FindColumn(m.ClrName)
            ?? throw new ODataException(501, "NotImplemented", $"Property '{m.Name}' can't be read on this endpoint; the service's log has the details.", m.Name,
                new InvalidOperationException($"Property '{m.Name}' binds to no column of {source.Description.Name}."));
        return (column.Name, column.StoreType);
    }

    /// <summary>The base query a scope reads: the root, an expansion's child, or the child source of an any/all lambda.</summary>
    private SqlSource SourceOf(Scope scope) =>
        scope == _plan.Root ? _root
        : _bindings.TryGetValue(scope, out var b) && b.Source is not null ? b.Source
        : scope.Navigation is { } nav ? ExpansionFor(scope.Parent!.Entity!, nav).Child
        : throw new InvalidOperationException("Unbound scope");

    /// <summary>
    /// Whether a member can be null where it is read: the C# member, or the source's column (a column SQL Server reads
    /// through a CTE, a derived table or an expression is described as nullable). Drives the D7 guards and null ordering.
    /// </summary>
    private bool IsNullable(Scope scope, ODataMember m)
    {
        if (m.Nullable)
        {
            return true;
        }

        if (_plan.Apply is { } a && scope == a.Output)
        {
            return m.Index < a.GroupBy.Length && IsNullable(_plan.Root, a.GroupBy[m.Index]);
        }

        return SourceOf(scope).Description.FindColumn(m.ClrName)?.Nullable == true;
    }
}
