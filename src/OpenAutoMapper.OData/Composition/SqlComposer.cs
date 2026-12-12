using System.Globalization;
using System.Text;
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
/// </summary>
internal sealed class SqlComposer
{
    private const string RowNumber = "oa_rn";
    private const string RowCount = "oa_cnt";

    /// <summary>Parameters per round trip, on both providers: SQL Server refuses a command with more than 2,100.</summary>
    internal const int MaxParameters = 2000;

    // LIKE patterns escape with '!' on both providers: no string literal mode reads it differently ('\\' would escape the
    // closing quote under PostgreSQL's standard_conforming_strings=off). '[' starts a character class on SQL Server; on
    // PostgreSQL '![' is a plain '[' too.
    private const string LikeEscape = " ESCAPE '!'";

    private bool _readKeys;
    private readonly ODataQueryPlan _plan;
    private readonly SqlSource _root;
    private readonly ISqlDialect _d;
    private readonly NavigationSources _sources;
    private readonly Dictionary<Scope, (string Alias, SqlSource? Source)> _bindings = [];
    private Dictionary<LiteralExpr, SqlParam>? _literals;
    private Dictionary<PLike, SqlParam>? _patterns;
    private Dictionary<Expr, Pred>? _lowered;
    private readonly Pred? _filter;
    private readonly ExpandNode[] _nodes;
    private readonly StringBuilder _sb = new(512);
    private SqlParam? _parentTake;
    private SqlParam? _skip;
    private SqlParam? _rowCap;
    private int _lambdaDepth;
    private int _nextNodeId;
    private int _composedLength;
    private readonly List<ParameterScope> _scopes = [];
    private bool _describe;
    private CancellationToken _cancellationToken;

    public SqlComposer(ODataQueryPlan plan, SqlSource root, NavigationSources sources)
    {
        _plan = plan;
        _root = root;
        _d = root.Dialect;
        _sources = sources;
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
        _nodes = BuildNodes(plan.Expand, null);
    }

    private ExpandNode[] BuildNodes(ExpandSpec[] specs, ExpandNode? parent)
    {
        var nodes = new ExpandNode[specs.Length];
        for (var i = 0; i < specs.Length; i++)
        {
            var node = new ExpandNode(specs[i], _sources.For(specs[i].Navigation), parent, ++_nextNodeId);
            _bindings[specs[i].Scope] = (node.Alias, node.Child);
            node.Children = BuildNodes(specs[i].Expand, node);
            nodes[i] = node;
        }

        return nodes;
    }

    /// <summary>
    /// Composes count + children + page for one request, for one round trip. Stops with a 400 as soon as the SQL passes
    /// <see cref="ODataLimits.MaxSqlLength"/>, and between statements when <paramref name="cancellationToken"/> is cancelled.
    /// Called once per composer.
    /// </summary>
    /// <param name="readKeys">Read the root rows' key columns even when $select leaves them out (a page hook).</param>
    public ComposedBatch Compose(int take, bool fetchOneMore, bool describe = true, bool readKeys = false, CancellationToken cancellationToken = default)
    {
        _readKeys = readKeys;
        _describe = describe;
        _cancellationToken = cancellationToken;
        var batchScope = _d.CreateBatchScope();
        batchScope.RecordDescriptions = describe;
        var statements = new List<ComposedStatement>(1 + _nodes.Length);
        var wantCount = _plan.Count || _plan.Kind == ODataRequestKind.Count;
        if (wantCount)
        {
            statements.Add(Statement(batchScope, CountStatement));
        }

        var hasPage = _plan.Kind != ODataRequestKind.Count && take > 0;
        var children = _nodes.Length == 0 ? [] : new List<(ExpandNode, ChildLayout)>(_nodes.Length);
        RowLayout page = RowLayout.Empty;
        if (hasPage)
        {
            _parentTake = new SqlParam(SqlValue.Of(take));
            _skip = _plan.Skip > 0 ? new SqlParam(SqlValue.Of(_plan.Skip)) : null;
            if (_nodes.Length > 0)
            {
                _rowCap = new SqlParam(SqlValue.Of((long)_plan.Limits.MaxResponseRows + 1));
                foreach (var node in PostOrder(_nodes))
                {
                    ChildLayout layout = null!;
                    statements.Add(Statement(batchScope, w => layout = ChildrenStatement(w, node)));
                    children.Add((node, layout));
                }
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
        scope.RecordDescriptions = _describe;

        // The base query's own parameters take the first numbers ($1…) or their own names (@tenantId) in every statement.
        for (var i = 0; i < _root.Parameters.Length; i++)
        {
            scope.Placeholder(_root.Parameters[i]);
        }

        _sb.Clear();
        var body = new SqlWriter(_d, scope, _sb);
        write(body);
        return Finished(body.ToString(), scope);
    }

    private ComposedStatement Finished(string sql, ParameterScope scope)
    {
        _composedLength += sql.Length;
        CheckLength(null);

        // SQL Server's statements share the batch's scope; PostgreSQL's each have their own (and repeat the base's).
        var exists = false;
        for (var i = 0; i < _scopes.Count; i++)
        {
            if (ReferenceEquals(_scopes[i], scope))
            {
                exists = true;
                break;
            }
        }

        if (!exists)
        {
            _scopes.Add(scope);
        }

        var totalParams = 0;
        for (var i = 0; i < _scopes.Count; i++)
        {
            totalParams += _scopes[i].Parameters.Count;
        }

        if (totalParams > MaxParameters)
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

    private void AppendBase(SqlWriter w, SqlSource source)
    {
        w.Append("(\n").Template(source.Description.Sql, source.Parameters).Append("\n)");
        CheckLength(w);
    }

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
        var ordinals = new int[output.Members.Length];
        Array.Fill(ordinals, -1);
        w.Append("SELECT ");
        var n = 0;
        var apply = _plan.Apply is not null ? new (ODataMember, int)[_plan.Select.Length] : [];
        foreach (var m in _plan.Select)
        {
            if (n > 0)
            {
                w.Append(", ");
            }

            AppendColumn(w, output, m);
            if (_plan.Apply is not null)
            {
                apply[n] = (m, n);
            }

            ordinals[m.Index] = n++;
        }

        int[] written = ordinals;
        int[] parentKeys;
        if (_nodes.Length == 0)
        {
            parentKeys = [];
        }
        else
        {
            parentKeys = new int[_nodes.Length];
            var addedExtra = false;
            for (var i = 0; i < _nodes.Length; i++)
            {
                var key = _nodes[i].Navigation.ParentKey;
                if (ordinals[key.Index] >= 0)
                {
                    parentKeys[i] = ordinals[key.Index];
                    continue;
                }

                if (!addedExtra)
                {
                    // Copy the selected ordinals before adding unselected expansion keys.
                    written = (int[])ordinals.Clone();
                    addedExtra = true;
                }

                if (n > 0)
                {
                    w.Append(", ");
                }

                AppendColumn(w, output, key);
                ordinals[key.Index] = n;
                parentKeys[i] = n++;
            }
        }

        if (n == 0)
        {
            throw ODataException.BadRequest("InvalidSelect", "$select selects nothing.", "$select");
        }

        // A page hook's keys: read after the selected members when $select leaves them out (never written).
        var keyOrdinals = Array.Empty<int>();
        if (_readKeys && _plan.Apply is null)
        {
            var keys = _plan.EntityType.KeyMembers;
            keyOrdinals = new int[keys.Length];
            for (var i = 0; i < keys.Length; i++)
            {
                var key = keys[i];
                if (ordinals[key.Index] >= 0)
                {
                    keyOrdinals[i] = ordinals[key.Index];
                    continue;
                }

                if (ReferenceEquals(written, ordinals))
                {
                    written = (int[])ordinals.Clone();
                }

                w.Append(", ");
                AppendColumn(w, output, key);
                ordinals[key.Index] = n;
                keyOrdinals[i] = n++;
            }
        }

        w.Append(" FROM ");
        AppendRelation(w);
        AppendWhere(w, _filter);
        AppendOrderBy(w, "q", output, _plan.OrderBy, StableKey());
        _d.AppendPaging(w, fetch, _skip);
        return new RowLayout(written, parentKeys, apply) { KeyOrdinals = keyOrdinals };
    }

    /// <summary>The children of one expansion for the whole page, numbered per parent (collections).</summary>
    private ChildLayout ChildrenStatement(SqlWriter w, ExpandNode node)
    {
        var spec = node.Spec;
        var nav = node.Navigation;
        var scope = spec.Scope;
        var ordinals = new int[scope.Members.Length];
        Array.Fill(ordinals, -1);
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
        var keyOrdinal = Ordinal(nav.ChildKey);
        var nestedKeys = node.Children.Select(c => Ordinal(c.Navigation.ParentKey)).ToArray();
        if (!node.IsCollection)
        {
            w.Append(" FROM ");
            AppendBase(w, node.Child);
            w.Append(" AS ").Append(node.Alias).Append(" WHERE ").Column(node.Alias, Col(scope, nav.ChildKey).Column).Append(" IN (");
            AppendParentKeys(w, node);
            w.Append(')');
            if (_d.PagingNeedsOrderBy)
            {
                w.Append(" ORDER BY (SELECT NULL)");
            }

            _d.AppendPaging(w, _rowCap!, null);   // no statement returns more rows than the response may hold, plus one
            return new ChildLayout(written, keyOrdinal, -1, -1, nestedKeys) { DateTimeZone = _plan.DateTimeZone };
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
        var needed = spec.Select.Append(nav.ChildKey).Concat(node.Children.Select(c => c.Navigation.ParentKey)).Distinct().ToArray();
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

        w.Append(" ORDER BY ").Column(alias, Col(scope, nav.ChildKey).Column).Append(", ").Column(alias, RowNumber);
        _d.AppendPaging(w, _rowCap!, null);
        return new ChildLayout(written, keyOrdinal, rowNumberOrdinal, countOrdinal, nestedKeys) { DateTimeZone = _plan.DateTimeZone };
    }

    /// <summary>
    /// <c>SELECT cols, ROW_NUMBER() OVER (PARTITION BY child key ORDER BY …) [, COUNT(*) OVER (…)] FROM (child base) AS cN
    /// WHERE cN.key IN (parent page keys) [AND nested filter]</c>.
    /// </summary>
    private void AppendChildRows(SqlWriter w, ExpandNode node, ODataMember[] columns, bool count)
    {
        var spec = node.Spec;
        var scope = spec.Scope;
        var childKey = Col(scope, node.Navigation.ChildKey).Column;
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
        AppendOrderBy(w, node.Alias, scope, spec.OrderBy, scope.Entity!.KeyMembers);
        w.Append(") AS ").Identifier(RowNumber);
        if (count)
        {
            w.Append(", ");
            _d.AppendAggregate(w, AggregateKind.Count, ValueKind.Int64, null);
            w.Append(" OVER (PARTITION BY ").Column(node.Alias, childKey).Append(") AS ").Identifier(RowCount);
        }

        w.Append(" FROM ");
        AppendBase(w, node.Child);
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
        node.UpToParam ??= new SqlParam(SqlValue.Of((long)spec.Skip + spec.Take));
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
        var parentKey = node.Navigation.ParentKey;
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
            AppendChildRows(w, parent, new[] { parentKey, parent.Navigation.ChildKey }.Distinct().ToArray(), count: false);
            w.Append(") AS ").Append(parent.PageAlias).Append(" WHERE ");
            AppendNestedPageCondition(w, parent);
            return;
        }

        w.Append("SELECT ").Column(parent.Alias, Col(parentScope, parentKey).Column).Append(" FROM ");
        AppendBase(w, parent.Child);
        w.Append(" AS ").Append(parent.Alias).Append(" WHERE ").Column(parent.Alias, Col(parentScope, parent.Navigation.ChildKey).Column).Append(" IN (");
        AppendParentKeys(w, parent);
        w.Append(')');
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
        _lowered ??= [];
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
    private ODataMember[] StableKey()
    {
        if (_plan.Apply is { } a)
        {
            var keys = new ODataMember[a.GroupBy.Length];
            Array.Copy(a.Output.Members, keys, keys.Length);
            return keys;
        }

        return _plan.EntityType.KeyMembers;
    }

    private void AppendOrderBy(SqlWriter w, string alias, Scope scope, OrderKey[] keys, ODataMember[] stable)
    {
        var written = 0;
        for (var i = 0; i < keys.Length; i++)
        {
            w.Append(written++ == 0 ? " ORDER BY " : ", ");
            w.Column(alias, Col(scope, keys[i].Member).Column);
            if (keys[i].Descending)
            {
                w.Append(" DESC");
            }

            _d.AppendNullOrdering(w.Sb, keys[i].Descending, IsNullable(scope, keys[i].Member));
        }

        for (var i = 0; i < stable.Length; i++)
        {
            var m = stable[i];
            var duplicate = false;
            for (var j = 0; j < keys.Length; j++)
            {
                if (keys[j].Member == m)
                {
                    duplicate = true;
                    break;
                }
            }

            if (duplicate)
            {
                continue;
            }

            w.Append(written++ == 0 ? " ORDER BY " : ", ");
            w.Column(alias, Col(scope, m).Column);
            _d.AppendNullOrdering(w.Sb, false, IsNullable(scope, m));
        }

        if (written == 0 && _d.PagingNeedsOrderBy)
        {
            w.Append(" ORDER BY (SELECT NULL)");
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
                AppendValue(w, c.Left, c.Right);
                w.Append(c.Op switch { CmpOp.Eq => " = ", CmpOp.Ne => " <> ", CmpOp.Gt => " > ", CmpOp.Ge => " >= ", CmpOp.Lt => " < ", _ => " <= " });
                AppendValue(w, c.Right, c.Left);
                break;
            case PLike like:
                {
                    AppendValue(w, like.Target, null);
                    _patterns ??= [];
                    if (!_patterns.TryGetValue(like, out var pattern))
                    {
                        var lit = like.Literal;
                        var esc = lit.AsSpan().IndexOfAny("!%_[") < 0
                            ? lit
                            : lit.Replace("!", "!!", StringComparison.Ordinal).Replace("%", "!%", StringComparison.Ordinal)
                                .Replace("_", "!_", StringComparison.Ordinal).Replace("[", "![", StringComparison.Ordinal);
                        var text = like.Kind switch { LikeKind.Contains => "%" + esc + "%", LikeKind.StartsWith => esc + "%", _ => "%" + esc };
                        _patterns[like] = pattern = new SqlParam(SqlValue.Of(text), LikeStoreType(StoreTypeOf(like.Target)));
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

    /// <summary>[NOT] EXISTS (SELECT 1 FROM (child base) AS lN WHERE lN.childKey = outer.parentKey AND …).</summary>
    private void AppendExists(SqlWriter w, PExists x)
    {
        var a = x.Source;
        var child = _sources.For(a.Navigation).Source;
        var alias = "l" + (++_lambdaDepth).ToString(CultureInfo.InvariantCulture);
        _bindings[a.Lambda] = (alias, child);
        if (x.Negated)
        {
            w.Append("NOT ");
        }

        w.Append("EXISTS (SELECT 1 FROM ");
        AppendBase(w, child);
        w.Append(" AS ").Append(alias);
        w.Append(" WHERE ").Column(alias, Col(a.Lambda, a.Navigation.ChildKey).Column).Append(" = ");
        AppendColumn(w, a.Outer, a.Navigation.ParentKey);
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
            case VFunc { Function: ScalarFunction.LocalNow }:
                if (peer is not null && HoldsInstants(peer))
                {
                    // A DateTime member over a timestamptz column holds instants: compared with now() itself.
                    _d.AppendFunction(w, ScalarFunction.Now, ValueKind.DateTimeOffset, []);
                }
                else
                {
                    var offset = new SqlParam(SqlValue.Of(_plan.DateTimeZone!.OffsetNowSeconds()));
                    _d.AppendFunction(w, ScalarFunction.LocalNow, ValueKind.Int32, [x => x.Param(offset)]);
                }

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
    /// A literal becomes one parameter, typed with the compared column's store type when the kinds match (an enum
    /// literal is its number, compared with an enum column of the same type).
    /// </summary>
    private SqlParam ParamFor(LiteralExpr literal, VExpr? peer)
    {
        _literals ??= [];
        if (_literals.TryGetValue(literal, out var p))
        {
            return p;
        }

        var value = literal.Value!.Value;
        if (literal.Instant is { } instant && peer is not null && HoldsInstants(peer))
        {
            // Converted to the zone's wall-clock time for a DateTime member, whose column holds instants after all
            // (timestamptz, read as DateTime with Kind Utc): the instant, as without a zone.
            value = SqlValue.Of(instant.UtcDateTime);
        }

        string? storeType = null;
        if (literal.EnumType is { } enumType)
        {
            if (peer is VMember { Member.Enum: { } peerEnum } pm && peerEnum.FullName == enumType.FullName)
            {
                storeType = StoreTypeOf(pm);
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

    /// <summary>
    /// Never bind a LIKE pattern as fixed-length char/nchar/bpchar: SQL Server right-pads fixed-length parameters (breaking
    /// startswith/contains) and caps widened nchar at 4000 (silently truncating long escaped patterns), while PostgreSQL
    /// strips trailing spaces when casting bpchar to text (turning endswith(x,' ') into LIKE '%').
    /// </summary>
    private static string? LikeStoreType(string? storeType)
    {
        if (storeType is null)
        {
            return null;
        }

        var span = storeType.AsSpan().Trim();
        var open = span.IndexOf('(');
        if (open >= 0)
        {
            span = span[..open].TrimEnd();
        }

        if (Ascii.EqualsIgnoreCase(span, "char")
            || Ascii.EqualsIgnoreCase(span, "nchar")
            || Ascii.EqualsIgnoreCase(span, "character")
            || Ascii.EqualsIgnoreCase(span, "bpchar"))
        {
            return null;
        }

        return storeType;
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    /// <summary>
    /// Whether a DateTime member's column holds instants (timestamptz, datetimeoffset), not wall-clock time. An $apply
    /// output reads through to its column: a group key, or the member a min or max aggregates. A column without a store
    /// type is taken for wall-clock time.
    /// </summary>
    private bool HoldsInstants(VExpr v)
    {
        var storeType = v is VMember { } m && _plan.Apply is { } a && m.Scope == a.Output && m.Member.Index >= a.GroupBy.Length
            ? a.Aggregates[m.Member.Index - a.GroupBy.Length] is { Kind: AggregateKind.Min or AggregateKind.Max, Source: { } source } ? Col(_plan.Root, source).StoreType : null
            : StoreTypeOf(v);
        if (string.IsNullOrWhiteSpace(storeType))
        {
            return false;
        }

        var t = storeType.Trim();
        return t.StartsWith("datetimeoffset", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("timestamptz", StringComparison.OrdinalIgnoreCase)
            || (t.StartsWith("timestamp", StringComparison.OrdinalIgnoreCase) && t.EndsWith("with time zone", StringComparison.OrdinalIgnoreCase)
                && !t.EndsWith("without time zone", StringComparison.OrdinalIgnoreCase));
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

        // The SQL generators give every OData member of the view model a column (ADR 0004 D8, OMSQL011).
        var source = SourceOf(scope);
        var column = source.Description.FindColumn(m.ClrName)
            ?? throw new InvalidOperationException($"Property '{m.Name}' binds to no column of {source.Description.Name}.");
        return (column.Name, column.StoreType);
    }

    /// <summary>The base query a scope reads: the root, an expansion's child, or the source of an any/all lambda.</summary>
    private SqlSource SourceOf(Scope scope) =>
        scope == _plan.Root ? _root
        : _bindings.TryGetValue(scope, out var b) && b.Source is not null ? b.Source
        : scope.Navigation is { } nav ? _sources.For(nav).Source
        : throw new InvalidOperationException("Unbound scope");

    /// <summary>
    /// Whether a member can be null where it is read: the C# member, or the source's column (a column SQL Server reads
    /// through a CTE or an expression is described as nullable; through a derived table the SQL Server generator carries the
    /// column's nullability since 1.4.0, as for a table column, and leaves it unknown under ROLLUP, CUBE or GROUPING SETS). Drives the D7 guards and null ordering.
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
