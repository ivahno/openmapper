using System.Globalization;
using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.OData.Language;

/// <summary>
/// Parses and validates system query options against the view model's member table into an
/// <see cref="ODataQueryPlan"/> (ADR 0004 D6). Anything outside the supported subset is a 400 that names the feature.
/// </summary>
internal static class ODataParser
{
    /// <summary>Canonical option names (lower case, no '$'): 4.01 makes names case-insensitive and the '$' optional.</summary>
    private static readonly string[] _supported = ["select", "filter", "orderby", "top", "skip", "count", "expand", "apply", "format"];

    private static readonly string[] _unsupported = ["search", "compute", "levels", "skiptoken", "deltatoken", "index", "schemaversion", "id"];

    private static readonly string[] _forbiddenOnEntity = ["filter", "orderby", "top", "skip", "count", "apply"];

    private static readonly string[] _forbiddenOnCount = ["select", "expand", "orderby", "top", "skip", "count"];

    private static readonly string[] _forbiddenOnSingle = ["filter", "orderby", "top", "skip", "count"];

    /// <summary>
    /// The canonical name of a query option, or null for a custom option (ignored). Names compare ignoring ASCII case
    /// only: culture or Unicode case rules would fold '$s\u212Aip' (KELVIN SIGN) into $skip or '$f\u0131lter' (dotless i)
    /// into $filter, so a name with any non-ASCII character is never a system option.
    /// </summary>
    public static string? Canonical(string name, bool nested = false)
    {
        var hasDollar = name.Length > 0 && name[0] == '$';
        var bare = hasDollar ? name.AsSpan(1) : name.AsSpan();
        if (System.Text.Ascii.IsValid(bare))
        {
            foreach (var s in _supported)
            {
                if (System.Text.Ascii.EqualsIgnoreCase(bare, s))
                {
                    return s;
                }
            }

            foreach (var u in _unsupported)
            {
                if (System.Text.Ascii.EqualsIgnoreCase(bare, u))
                {
                    throw ODataException.NotSupported($"Query option '{name}'", name);
                }
            }
        }

        if (hasDollar || nested)
        {
            throw ODataException.BadRequest("UnknownQueryOption", $"Query option '{name}' is not a system query option.", name);
        }

        return null;
    }

    /// <summary>
    /// Sorts raw query options into system options (canonical names) and parameter aliases (<c>@name</c>), rejecting
    /// duplicates and NUL characters. Custom options are ignored.
    /// </summary>
    public static (Dictionary<string, string> Options, Dictionary<string, string> Aliases) Collect(IEnumerable<KeyValuePair<string, string>> raw)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in raw)
        {
            if (name.Contains('\0', StringComparison.Ordinal) || value.Contains('\0', StringComparison.Ordinal))
            {
                throw ODataException.BadRequest("InvalidLiteral", "A NUL character (%00) is not allowed in the query.", name.Replace("\0", "", StringComparison.Ordinal));
            }

            if (name.StartsWith('@'))
            {
                var alias = name[1..];
                if (alias.Length == 0 || !(char.IsAsciiLetter(alias[0]) || alias[0] == '_') || !alias.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                {
                    throw ODataException.BadRequest("SyntaxError", $"'{name}' is not a valid parameter alias name.", name);
                }

                if (!aliases.TryAdd(alias, value))
                {
                    throw ODataException.BadRequest("DuplicateQueryOption", $"Parameter alias '{name}' appears more than once.", name);
                }

                continue;
            }

            if (Canonical(name) is { } canonical && !options.TryAdd(canonical, value))
            {
                throw ODataException.BadRequest("DuplicateQueryOption", $"Query option '{canonical}' appears more than once (names are case-insensitive and '$' is optional).", name);
            }
        }

        return (options, aliases);
    }

    public static ODataQueryPlan Parse(
        ODataEntityType type,
        IReadOnlyDictionary<string, string> options,
        IReadOnlyDictionary<string, string> aliases,
        ODataRequestKind kind,
        string? key,
        ODataLimits limits,
        ODataTimeZone? zone = null,
        bool preserveSelectOrder = false)
    {
        var root = Scope.Of(type);
        var budget = new ExpressionBudget(limits) { DateTimeZone = zone };
        string? Get(string k) => options.TryGetValue(k, out var v) ? v : null;
        if (Get("format") is { } format && !System.Text.Ascii.EqualsIgnoreCase(format, "json")
            && !(format.Length >= 16 && System.Text.Ascii.EqualsIgnoreCase(format.AsSpan(0, 16), "application/json")))
        {
            throw ODataException.NotSupported($"$format={format}", "$format");
        }

        if (kind == ODataRequestKind.Entity)
        {
            foreach (var forbidden in _forbiddenOnEntity)
            {
                if (Get(forbidden) is not null)
                {
                    throw ODataException.BadRequest("InvalidQueryOption", $"${forbidden} does not apply to a single entity.", "$" + forbidden);
                }
            }
        }

        if (kind == ODataRequestKind.Count)
        {
            foreach (var forbidden in _forbiddenOnCount)
            {
                if (Get(forbidden) is not null)
                {
                    throw ODataException.BadRequest("InvalidQueryOption", $"${forbidden} does not apply to /$count.", "$" + forbidden);
                }
            }
        }

        ApplySpec? apply = null;
        Expr? applyFilter = null;
        if (Get("apply") is { } a)
        {
            (apply, applyFilter) = ParseApply(a, root, budget, aliases);
        }

        if (apply is not null && Get("expand") is not null)
        {
            throw ODataException.NotSupported("$expand together with $apply", "$expand");
        }

        var o = ParseOptions(Get, apply?.Output ?? root, "", budget, aliases, depth: 1, defaultTop: null, preserveSelectOrder);
        var filter = o.Filter;
        if (applyFilter is not null)
        {
            filter = filter is null ? applyFilter : new LogicalExpr(false, applyFilter, filter);
        }

        return new ODataQueryPlan
        {
            EntityType = type,
            Root = root,
            Kind = kind,
            Apply = apply,
            Select = o.Select,
            SelectOrder = o.SelectOrder,
            SelectExplicit = o.SelectExplicit,
            Filter = filter,
            OrderBy = o.OrderBy,
            Top = o.Top,
            Skip = o.Skip,
            Count = o.Count,
            Expand = o.Expand,
            Key = kind == ODataRequestKind.Entity ? ParseKey(type, key ?? "") : null,
            Limits = limits,
            DateTimeZone = zone,
            UsesNavigations = budget.AnyAll > 0,
        };
    }

    /// <summary>
    /// The option set of the request (<paramref name="prefix"/> "") or of an <c>$expand</c> item
    /// (<c>"$expand(Lines)/"</c>, which also names the option in errors), over <paramref name="scope"/>.
    /// </summary>
    private static QueryOptions ParseOptions(Func<string, string?> get, Scope scope, string prefix, ExpressionBudget budget,
        IReadOnlyDictionary<string, string> aliases, int depth, int? defaultTop, bool preserveSelectOrder = false)
    {
        var limits = budget.Limits;
        var filter = get("filter") is { } f ? ParseFilter(f, scope, prefix + "$filter", budget, aliases) : null;
        var orderBy = get("orderby") is { } ob ? ParseOrderBy(ob, scope, prefix + "$orderby", budget) : [];
        var expand = get("expand") is { } ex ? ParseExpand(ex, scope.Entity!, budget, aliases, depth) : [];
        var (select, selectOrder, explicitSelect) = get("select") is { } s ? ParseSelect(s, scope, expand, prefix + "$select", preserveSelectOrder) : (scope.Members, null, false);
        return new QueryOptions
        {
            Select = select,
            SelectOrder = selectOrder,
            SelectExplicit = explicitSelect,
            Filter = filter,
            OrderBy = orderBy,
            Top = get("top") is { } t ? ParseInt(t, prefix + "$top", limits.MaxTop) : defaultTop,
            Skip = get("skip") is { } sk ? ParseInt(sk, prefix + "$skip", limits.MaxSkip) : 0,
            Count = get("count") is { } c && ParseBool(c, prefix + "$count"),
            Expand = expand,
        };
    }

    private static int ParseInt(string text, string target, int max)
    {
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var v))
        {
            throw ODataException.BadRequest("InvalidValue", $"{target} must be a non-negative integer.", target);
        }

        if (v > max)
        {
            throw ODataException.BadRequest("LimitExceeded", $"{target} must not exceed {max.ToString(CultureInfo.InvariantCulture)}.", target);
        }

        return v;
    }

    private static bool ParseBool(string text, string target) =>
        System.Text.Ascii.EqualsIgnoreCase(text, "true") ? true
        : System.Text.Ascii.EqualsIgnoreCase(text, "false") ? false
        : throw ODataException.BadRequest("InvalidValue", $"{target} must be true or false.", target);

    private static SqlValue ParseKey(ODataEntityType type, string text)
    {
        if (type.Key.Length != 1)
        {
            throw ODataException.NotSupported("Composite keys");
        }

        var keyMember = type.Members[type.Key[0]];
        var raw = text;
        if (raw.StartsWith(keyMember.Name + "=", StringComparison.Ordinal))
        {
            raw = raw[(keyMember.Name.Length + 1)..];
        }

        SqlValue? value;
        Lexer lx;
        try
        {
            lx = new Lexer(raw, "key");
            value = (lx.Kind, keyMember.Kind) switch
            {
                (Tok.Int, ValueKind.Int64) => SqlValue.Of(lx.Int),
                (Tok.Int, ValueKind.Int32) when lx.Int is >= int.MinValue and <= int.MaxValue => SqlValue.Of((int)lx.Int),
                (Tok.Int, ValueKind.Int16) when lx.Int is >= short.MinValue and <= short.MaxValue => SqlValue.Of((short)lx.Int),
                (Tok.Int, ValueKind.Byte) when lx.Int is >= byte.MinValue and <= byte.MaxValue => SqlValue.Of((byte)lx.Int),
                (Tok.Str, ValueKind.String) => SqlValue.Of(lx.Str),
                (Tok.Guid, ValueKind.Guid) => SqlValue.Of(lx.Guid),
                _ => null,
            };
            if (value is not null)
            {
                lx.Next();
            }
        }
        catch (ODataException)
        {
            value = null;
            lx = null!;
        }

        if (value is null || keyMember.Enum is not null || lx.Kind != Tok.End)
        {
            throw ODataException.BadRequest("InvalidKey", $"'{text}' is not a valid {keyMember.EdmType} key.", "key");
        }

        return value.Value;
    }

    // ---------------- $select ----------------

    private static (ODataMember[] Select, ODataMember[]? SelectOrder, bool Explicit) ParseSelect(string text, Scope scope, ExpandSpec[] expand, string target, bool preserveOrder)
    {
        var lx = new Lexer(text, target);
        var members = scope.Members;
        Span<bool> selected = members.Length <= 64 ? stackalloc bool[members.Length] : new bool[members.Length];
        List<ODataMember>? listed = preserveOrder ? new List<ODataMember>() : null;
        var count = 0;
        var star = false;
        while (true)
        {
            if (lx.Kind == Tok.Star)
            {
                star = true;
                lx.Next();
            }
            else
            {
                var name = lx.TakeIdentifier("a property name");
                if (scope.Find(name) is { } m)
                {
                    if (!selected[m.Index])
                    {
                        selected[m.Index] = true;
                        count++;
                        listed?.Add(m);
                    }
                }
                else if (scope.Entity?.FindNavigation(name) is { } nav)
                {
                    if (!Array.Exists(expand, e => e.Navigation == nav))
                    {
                        throw ODataException.NotSupported($"Selecting navigation '{nav.Name}' without expanding it", target);
                    }
                }
                else
                {
                    throw UnknownProperty(name, scope, target);
                }

                if (lx.Kind == Tok.Slash)
                {
                    throw ODataException.NotSupported("Paths in $select", target);
                }
            }

            if (lx.Kind != Tok.Comma)
            {
                break;
            }

            lx.Next();
        }

        lx.ExpectEnd();
        if (star)
        {
            return (members, null, true);
        }

        // Members keep declaration order in the payload whatever order $select lists them in.
        var result = new ODataMember[count];
        var pos = 0;
        for (var i = 0; i < members.Length; i++)
        {
            if (selected[i])
            {
                result[pos++] = members[i];
            }
        }

        return (result, listed is null ? null : [.. listed], true);
    }

    // ---------------- $orderby ----------------

    private static OrderKey[] ParseOrderBy(string text, Scope scope, string target, ExpressionBudget budget)
    {
        var lx = new Lexer(text, target);
        var keys = new List<OrderKey>();
        while (true)
        {
            var name = lx.TakeIdentifier("a property name");
            if (lx.Kind is Tok.Slash or Tok.LParen)
            {
                throw ODataException.NotSupported("Expressions other than a property in $orderby", target);
            }

            var m = scope.Find(name) ?? throw UnknownProperty(name, scope, target);
            var desc = false;
            if (lx.IsWord("desc"))
            {
                desc = true;
                lx.Next();
            }
            else if (lx.IsWord("asc"))
            {
                lx.Next();
            }

            // A member already sorted on is ignored (the first key decides), so a $orderby has at most one key per member;
            // each key costs a node of the request's budget, which bounds them after $apply, whose members the client names.
            if (!keys.Exists(k => k.Member == m))
            {
                budget.Count(lx);
                keys.Add(new OrderKey(m, desc));
            }

            if (lx.Kind != Tok.Comma)
            {
                break;
            }

            lx.Next();
        }

        lx.ExpectEnd();
        return [.. keys];
    }

    // ---------------- $expand ----------------

    private static ExpandSpec[] ParseExpand(string text, ODataEntityType parent, ExpressionBudget budget, IReadOnlyDictionary<string, string> aliases, int depth)
    {
        var limits = budget.Limits;
        if (depth > limits.MaxExpansionDepth)
        {
            throw ODataException.BadRequest("LimitExceeded", $"$expand is limited to depth {limits.MaxExpansionDepth.ToString(CultureInfo.InvariantCulture)}.", "$expand");
        }

        var result = new List<ExpandSpec>();
        foreach (var item in SplitTopLevel(text, ',', "$expand"))
        {
            var trimmed = item.Trim();
            var open = trimmed.IndexOf('(', StringComparison.Ordinal);
            var name = open < 0 ? trimmed : trimmed[..open].Trim();
            if (name == "*")
            {
                throw ODataException.NotSupported("$expand=*", "$expand");
            }

            if (name.EndsWith("/$ref", StringComparison.Ordinal) || name.EndsWith("/$count", StringComparison.Ordinal))
            {
                throw ODataException.NotSupported($"$expand={name}", "$expand");
            }

            if (name.Contains('/', StringComparison.Ordinal) || name.Contains('.', StringComparison.Ordinal))
            {
                throw ODataException.NotSupported("Paths and type casts in $expand", "$expand");
            }

            var nav = parent.FindNavigation(name);
            if (nav is null)
            {
                throw parent.FindMember(name) is not null
                    ? ODataException.BadRequest("InvalidExpand", $"'{name}' is not a navigation property of {parent.Name}; it is always included.", "$expand")
                    : ODataException.BadRequest("UnknownNavigation", $"'{name}' is not a navigation property of {parent.Name}.", "$expand");
            }

            if (result.Exists(e => e.Navigation == nav))
            {
                throw ODataException.BadRequest("DuplicateExpand", $"'{name}' is expanded twice.", "$expand");
            }

            budget.Expand();

            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            if (open >= 0)
            {
                if (!trimmed.EndsWith(')'))
                {
                    throw ODataException.BadRequest("SyntaxError", $"Unbalanced parentheses in $expand of '{name}'.", "$expand");
                }

                var inner = trimmed[(open + 1)..^1];
                if (inner.Trim().Length > 0)
                {
                    foreach (var opt in SplitTopLevel(inner, ';', "$expand"))
                    {
                        var eq = opt.IndexOf('=', StringComparison.Ordinal);
                        if (eq <= 0)
                        {
                            throw ODataException.BadRequest("SyntaxError", $"Expected name=value in $expand options of '{name}'.", "$expand");
                        }

                        var canonical = Canonical(opt[..eq].Trim(), nested: true)!;
                        if (canonical is "apply" or "format")
                        {
                            throw ODataException.NotSupported($"${canonical} inside $expand", "$expand");
                        }

                        if (!nav.IsCollection && Array.IndexOf(_forbiddenOnSingle, canonical) >= 0)
                        {
                            throw ODataException.BadRequest("InvalidQueryOption", $"${canonical} does not apply to the single-valued navigation '{nav.Name}'.", "$expand");
                        }

                        if (!options.TryAdd(canonical, opt[(eq + 1)..]))
                        {
                            throw ODataException.BadRequest("DuplicateQueryOption", $"${canonical} appears twice in $expand of '{name}'.", "$expand");
                        }
                    }
                }
            }

            var scope = Scope.Of(nav.Target);
            var o = ParseOptions(k => options.TryGetValue(k, out var v) ? v : null, scope, $"$expand({name})/", budget, aliases, depth + 1, limits.MaxTop);
            result.Add(new ExpandSpec
            {
                Navigation = nav,
                Scope = scope,
                Select = o.Select,
                SelectExplicit = o.SelectExplicit,
                Filter = o.Filter,
                OrderBy = o.OrderBy,
                Top = o.Top,
                Skip = o.Skip,
                Count = o.Count,
                Expand = o.Expand,
            });
        }

        return [.. result];
    }

    /// <summary>Splits on <paramref name="separator"/> outside parentheses and string literals.</summary>
    private static List<string> SplitTopLevel(string text, char separator, string target)
    {
        var parts = new List<string>();
        int depth = 0, start = 0;
        var inString = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                if (c == '\'')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\'')
                    {
                        i++;
                    }
                    else
                    {
                        inString = false;
                    }
                }

                continue;
            }

            if (c == '\'')
            {
                inString = true;
            }
            else if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                if (--depth < 0)
                {
                    throw ODataException.BadRequest("SyntaxError", "Unbalanced parentheses.", target);
                }
            }
            else if (c == separator && depth == 0)
            {
                parts.Add(text[start..i]);
                start = i + 1;
            }
        }

        if (depth != 0 || inString)
        {
            throw ODataException.BadRequest("SyntaxError", "Unbalanced parentheses or unterminated string.", target);
        }

        parts.Add(text[start..]);
        if (parts.Exists(p => p.Trim().Length == 0))
        {
            throw ODataException.BadRequest("SyntaxError", "Empty item.", target);
        }

        return parts;
    }

    // ---------------- $apply ----------------

    /// <summary>
    /// The type an aggregate yields (each dialect casts where its database differs, so both providers agree): counts are
    /// Int64, a sum of integers Int64, an average of integers Double, and otherwise the member's own type.
    /// </summary>
    private static ValueKind AggregateResultKind(AggregateKind aggregate, ValueKind source) => aggregate switch
    {
        AggregateKind.Count or AggregateKind.CountDistinct => ValueKind.Int64,
        AggregateKind.Sum => ValueKinds.IsIntegral(source) ? ValueKind.Int64 : source,
        AggregateKind.Average => ValueKinds.IsIntegral(source) ? ValueKind.Double : source,
        _ => source,
    };

    private static (ApplySpec?, Expr?) ParseApply(string text, Scope root, ExpressionBudget budget, IReadOnlyDictionary<string, string> aliases)
    {
        var lx = new Lexer(text, "$apply");
        Expr? preFilter = null;
        ODataMember[]? groups = null;
        var aggs = new List<(AggregateKind Kind, ODataMember? Source, string Alias)>();
        var grouped = false;
        while (true)
        {
            if (grouped)
            {
                throw ODataException.NotSupported($"Transformation '{lx.Span}' after groupby/aggregate", "$apply");
            }

            // Each filter(…) step has at least one node, so the request's node budget (MaxNodeCount) bounds the steps.
            if (lx.IsWord("filter"))
            {
                lx.Next();
                lx.Expect(Tok.LParen, "'('");
                var e = new FilterParser(lx, root, budget, aliases).ParseBoolExpr();
                lx.Expect(Tok.RParen, "')'");
                preFilter = preFilter is null ? e : new LogicalExpr(false, preFilter, e);
            }
            else if (lx.IsWord("groupby"))
            {
                lx.Next();
                lx.Expect(Tok.LParen, "'('");
                lx.Expect(Tok.LParen, "'(' before grouping properties");
                var list = new List<ODataMember>();
                while (true)
                {
                    var name = lx.TakeIdentifier("a property name");
                    if (lx.Kind == Tok.Slash)
                    {
                        throw ODataException.NotSupported("Paths in groupby", "$apply");
                    }

                    var m = root.Find(name) ?? throw UnknownProperty(name, root, "$apply");
                    if (list.Contains(m))
                    {
                        throw ODataException.BadRequest("InvalidApply", $"Property '{m.Name}' is grouped twice.", "$apply");
                    }

                    list.Add(m);
                    if (lx.Kind != Tok.Comma)
                    {
                        break;
                    }

                    lx.Next();
                }

                lx.Expect(Tok.RParen, "')'");
                if (lx.Kind == Tok.Comma)
                {
                    lx.Next();
                    lx.ExpectWord("aggregate");
                    ParseAggregates(lx, root, aggs, budget);
                }

                lx.Expect(Tok.RParen, "')'");
                groups = [.. list];
                grouped = true;
            }
            else if (lx.IsWord("aggregate"))
            {
                lx.Next();
                ParseAggregates(lx, root, aggs, budget);
                groups = [];
                grouped = true;
            }
            else
            {
                throw ODataException.NotSupported($"Transformation '{lx.Span}' (supported: filter, groupby, aggregate)", "$apply");
            }

            if (lx.Kind != Tok.Slash)
            {
                break;
            }

            lx.Next();
        }

        lx.ExpectEnd();
        if (groups is null)
        {
            return (null, preFilter);   // filter(...) only: the same as $filter on the entity set
        }

        // The output relation: grouping properties keep their names; aggregates are named by their aliases.
        var outMembers = new List<ODataMember>();
        foreach (var g in groups)
        {
            outMembers.Add(new ODataMember(outMembers.Count, g.Name, g.Name, g.Kind, g.Nullable, g.Enum));
        }

        var specs = new List<AggregateSpec>();
        foreach (var (kind, source, alias) in aggs)
        {
            if (outMembers.Exists(m => m.Name == alias))
            {
                throw ODataException.BadRequest("InvalidApply", $"Alias '{alias}' collides with another output property.", "$apply");
            }

            var resultKind = AggregateResultKind(kind, source?.Kind ?? ValueKind.Int64);
            var nullable = kind is not (AggregateKind.Count or AggregateKind.CountDistinct);
            var enumType = kind is AggregateKind.Min or AggregateKind.Max ? source!.Enum : null;
            var output = new ODataMember(outMembers.Count, alias, alias, resultKind, nullable, enumType);
            outMembers.Add(output);
            specs.Add(new AggregateSpec(kind, source, output));
        }

        return (new ApplySpec(preFilter, groups, [.. specs], new Scope(null, [.. outMembers])), null);
    }

    /// <summary>Each aggregate costs two nodes of the request's budget, its expression and its alias.</summary>
    private static void ParseAggregates(Lexer lx, Scope root, List<(AggregateKind, ODataMember?, string)> aggs, ExpressionBudget budget)
    {
        lx.Expect(Tok.LParen, "'('");
        while (true)
        {
            budget.Count(lx);
            AggregateKind kind;
            ODataMember? source = null;
            if (lx.IsWord("$count"))
            {
                lx.Next();
                kind = AggregateKind.Count;
            }
            else
            {
                var name = lx.TakeIdentifier("a property name");
                if (lx.Kind == Tok.Slash)
                {
                    throw ODataException.NotSupported("Paths in aggregate", "$apply");
                }

                source = root.Find(name) ?? throw UnknownProperty(name, root, "$apply");
                lx.ExpectWord("with");
                var method = lx.Span.ToString();
                kind = method switch
                {
                    "sum" => AggregateKind.Sum,
                    "average" => AggregateKind.Average,
                    "min" => AggregateKind.Min,
                    "max" => AggregateKind.Max,
                    "countdistinct" => AggregateKind.CountDistinct,
                    _ => throw lx.Error("UnknownAggregate", $"Aggregation method '{method}' is not supported (sum, average, min, max, countdistinct)"),
                };
                if (kind is AggregateKind.Sum or AggregateKind.Average && (source.Enum is not null || !Kinds.IsNumeric(source.Kind)))
                {
                    throw lx.Error("TypeError", $"'{method}' requires a numeric property; '{source.Name}' is {source.EdmType}");
                }

                if (kind is AggregateKind.Min or AggregateKind.Max && source.Kind is ValueKind.Guid or ValueKind.Boolean)
                {
                    throw lx.Error("TypeError", $"'{method}' is not supported on {source.EdmType}");
                }

                lx.Next();
            }

            lx.ExpectWord("as");
            budget.Count(lx);
            if (lx.Kind != Tok.Ident || lx.Span[0] == '$' || lx.Length > 128 || lx.Span.Contains('.'))
            {
                throw lx.Error("SyntaxError", "Expected an alias");
            }

            var alias = lx.Span.ToString();
            lx.Next();
            if (aggs.Exists(a => a.Item3 == alias))
            {
                throw lx.Error("InvalidApply", $"Alias '{alias}' is used twice");
            }

            aggs.Add((kind, source, alias));
            if (lx.Kind != Tok.Comma)
            {
                break;
            }

            lx.Next();
        }

        lx.Expect(Tok.RParen, "')'");
    }

    // ---------------- $filter ----------------

    private static Expr ParseFilter(string text, Scope scope, string target, ExpressionBudget budget, IReadOnlyDictionary<string, string> aliases)
    {
        var lx = new Lexer(text, target);
        var e = new FilterParser(lx, scope, budget, aliases).ParseBoolExpr();
        lx.ExpectEnd();
        return e;
    }

    internal static ODataException UnknownProperty(string name, Scope scope, string target) =>
        ODataException.BadRequest("UnknownProperty", $"Property '{name}' does not exist on {scope.Entity?.Name ?? "the aggregated result"}.", target);
}
