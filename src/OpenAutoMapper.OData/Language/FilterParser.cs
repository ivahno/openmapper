using System.Globalization;
using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.OData.Language;

/// <summary>
/// One request's expression budget (ADR 0004 D8): nodes (<see cref="ODataLimits.MaxNodeCount"/>) and any/all operators
/// (<see cref="ODataLimits.MaxAnyAllCount"/>) are counted over $filter, every $apply step, every $expand option at every
/// level and every expansion of a parameter alias together, so spreading an expression over options asks no more. An
/// $apply aggregate costs two nodes (its expression and its alias) and a $orderby key one: after $apply the client names
/// the output members, so the member table alone doesn't bound the sort keys.
/// </summary>
internal sealed class ExpressionBudget(ODataLimits limits)
{
    public ODataLimits Limits { get; } = limits;

    /// <summary>The zone of DateTime members (null: UTC, as 1.3.1), for literals and now() compared with them.</summary>
    public ODataTimeZone? DateTimeZone { get; init; }

    public int Nodes { get; set; }

    public int AnyAll { get; set; }

    public int Expands { get; set; }

    /// <summary>Counts one node, or throws a 400 (LimitExceeded) at the lexer's position.</summary>
    public void Count(Lexer lx)
    {
        if (++Nodes > Limits.MaxNodeCount)
        {
            throw lx.Error("LimitExceeded", $"The request's expressions have more than {Limits.MaxNodeCount.ToString(CultureInfo.InvariantCulture)} nodes in all (MaxNodeCount covers $filter, $apply, $orderby, $expand and parameter aliases together)");
        }
    }

    /// <summary>Counts one $expand item across all nesting levels (bounded by both MaxExpandCount and MaxNodeCount).</summary>
    public void Expand()
    {
        if (++Expands > Limits.MaxExpandCount)
        {
            throw ODataException.BadRequest("LimitExceeded", $"The request expands more than {Limits.MaxExpandCount.ToString(CultureInfo.InvariantCulture)} navigations in all (MaxExpandCount).", "$expand");
        }

        if (++Nodes > Limits.MaxNodeCount)
        {
            throw ODataException.BadRequest("LimitExceeded", $"The request's expressions have more than {Limits.MaxNodeCount.ToString(CultureInfo.InvariantCulture)} nodes in all (MaxNodeCount covers $filter, $apply, $orderby, $expand and parameter aliases together).", "$expand");
        }
    }
}

/// <summary>
/// Recursive descent over OData's precedence: or &lt; and &lt; not &lt; comparison (eq ne gt ge lt le in has) &lt;
/// additive (add sub) &lt; multiplicative (mul div mod) &lt; unary minus &lt; primary. Every node is counted against the
/// request's <see cref="ExpressionBudget"/> and nesting is bounded, so no input can exhaust the stack.
/// </summary>
internal sealed class FilterParser
{
    private const int MaxDepth = 64;

    /// <summary>
    /// How deep function calls may nest (<c>tolower(trim(Name))</c> is 2). Fixed: SQL Server writes <c>indexof</c> as a
    /// subquery and allows 32 nested subqueries in a statement, so a higher limit would only bring back 500s.
    /// </summary>
    private const int MaxFunctionDepth = 8;

    private static readonly string[] _knownUnsupportedFunctions =
    [
        "matchesPattern", "fractionalseconds", "totalseconds", "totaloffsetminutes", "mindatetime", "maxdatetime",
        "isof", "hassubset", "hassubsequence", "case", "geo.distance", "geo.intersects", "geo.length",
    ];

    /// <summary>
    /// The canonical functions, in one table: how many arguments each takes, what it becomes (a LIKE for contains,
    /// startswith and endswith; a scalar function otherwise), what its arguments must be, and the kind of its result
    /// (null: its argument's kind).
    /// </summary>
    private static readonly Dictionary<string, (int Min, int Max, ScalarFunction Function, LikeKind? Like, Arguments Arguments, ValueKind? Result)> _functions = new(StringComparer.Ordinal)
    {
        ["contains"] = (2, 2, default, LikeKind.Contains, Arguments.Strings, null),
        ["startswith"] = (2, 2, default, LikeKind.StartsWith, Arguments.Strings, null),
        ["endswith"] = (2, 2, default, LikeKind.EndsWith, Arguments.Strings, null),
        ["indexof"] = (2, 2, ScalarFunction.IndexOf, null, Arguments.Strings, ValueKind.Int32),
        ["concat"] = (2, 2, ScalarFunction.Concat, null, Arguments.Strings, ValueKind.String),
        ["substring"] = (2, 3, ScalarFunction.Substring, null, Arguments.StringThenIntegers, ValueKind.String),
        ["tolower"] = (1, 1, ScalarFunction.ToLower, null, Arguments.Strings, ValueKind.String),
        ["toupper"] = (1, 1, ScalarFunction.ToUpper, null, Arguments.Strings, ValueKind.String),
        ["trim"] = (1, 1, ScalarFunction.Trim, null, Arguments.Strings, ValueKind.String),
        ["length"] = (1, 1, ScalarFunction.Length, null, Arguments.Strings, ValueKind.Int32),
        ["year"] = (1, 1, ScalarFunction.Year, null, Arguments.Date, ValueKind.Int32),
        ["month"] = (1, 1, ScalarFunction.Month, null, Arguments.Date, ValueKind.Int32),
        ["day"] = (1, 1, ScalarFunction.Day, null, Arguments.Date, ValueKind.Int32),
        ["hour"] = (1, 1, ScalarFunction.Hour, null, Arguments.Time, ValueKind.Int32),
        ["minute"] = (1, 1, ScalarFunction.Minute, null, Arguments.Time, ValueKind.Int32),
        ["second"] = (1, 1, ScalarFunction.Second, null, Arguments.Time, ValueKind.Int32),
        ["date"] = (1, 1, ScalarFunction.Date, null, Arguments.DateTime, ValueKind.DateOnly),
        ["time"] = (1, 1, ScalarFunction.Time, null, Arguments.DateTime, ValueKind.TimeOnly),
        ["round"] = (1, 1, ScalarFunction.Round, null, Arguments.Number, null),
        ["floor"] = (1, 1, ScalarFunction.Floor, null, Arguments.Number, null),
        ["ceiling"] = (1, 1, ScalarFunction.Ceiling, null, Arguments.Number, null),
        ["now"] = (0, 0, ScalarFunction.Now, null, Arguments.None, ValueKind.DateTimeOffset),
    };

    /// <summary>What a canonical function's arguments must be (<see cref="CheckArgument"/>).</summary>
    private enum Arguments
    {
        None,
        Strings,
        StringThenIntegers,
        Date,
        Time,
        DateTime,
        Number,
    }

    private readonly Scope _scope;
    private readonly ExpressionBudget _budget;
    private readonly ODataLimits _limits;
    private readonly ODataTimeZone? _zone;
    private readonly IReadOnlyDictionary<string, string> _aliases;
    private List<Scope>? _lambdas;
    private Lexer _lx;
    private int _depth;
    private int _callDepth;
    private bool _inAlias;

    public FilterParser(Lexer lexer, Scope scope, ExpressionBudget budget, IReadOnlyDictionary<string, string> aliases)
    {
        _lx = lexer;
        _scope = scope;
        _budget = budget;
        _limits = budget.Limits;
        _zone = budget.DateTimeZone;
        _aliases = aliases;
    }

    public Expr ParseBoolExpr() => Bool(ParseOr());

    private void Count() => _budget.Count(_lx);

    private void Enter()
    {
        Count();
        if (++_depth > MaxDepth)
        {
            throw _lx.Error("LimitExceeded", $"The expression is nested more than {MaxDepth.ToString(CultureInfo.InvariantCulture)} levels deep");
        }
    }

    private Expr ParseOr()
    {
        var left = ParseAnd();
        while (_lx.IsWord("or"))
        {
            _lx.Next();
            Count();
            left = new LogicalExpr(true, Bool(left), Bool(ParseAnd()));
        }

        return left;
    }

    private Expr ParseAnd()
    {
        var left = ParseNot();
        while (_lx.IsWord("and"))
        {
            _lx.Next();
            Count();
            left = new LogicalExpr(false, Bool(left), Bool(ParseNot()));
        }

        return left;
    }

    private Expr ParseNot()
    {
        if (!_lx.IsWord("not"))
        {
            return ParseComparison();
        }

        _lx.Next();
        Enter();
        var inner = Bool(ParseNot());
        _depth--;
        return new NotExpr(inner);
    }

    private Expr ParseComparison()
    {
        var left = ParseAdditive();
        if (_lx.Kind != Tok.Ident)
        {
            return left;
        }

        var word = _lx.Span;
        CmpOp? op = word switch
        {
            "eq" => CmpOp.Eq,
            "ne" => CmpOp.Ne,
            "gt" => CmpOp.Gt,
            "ge" => CmpOp.Ge,
            "lt" => CmpOp.Lt,
            "le" => CmpOp.Le,
            _ => null,
        };
        if (op is { } o)
        {
            _lx.Next();
            Count();
            return MakeCompare(left, o, ParseAdditive());
        }

        if (word.SequenceEqual("in"))
        {
            _lx.Next();
            Count();
            return ParseIn(left);
        }

        if (word.SequenceEqual("has"))
        {
            _lx.Next();
            Count();
            return ParseHas(left);
        }

        if (word.SequenceEqual("isof") || word.SequenceEqual("divby"))
        {
            throw ODataException.NotSupported($"Operator '{word}'", _lx.Target);
        }

        return left;
    }

    private Expr ParseAdditive()
    {
        var left = ParseMultiplicative();
        while (_lx.IsWord("add") || _lx.IsWord("sub"))
        {
            var op = _lx.IsWord("add") ? ArithOp.Add : ArithOp.Sub;
            _lx.Next();
            Count();
            left = MakeArith(op, left, ParseMultiplicative());
        }

        return left;
    }

    private Expr ParseMultiplicative()
    {
        var left = ParseUnary();
        while (true)
        {
            ArithOp op;
            if (_lx.IsWord("mul"))
            {
                op = ArithOp.Mul;
            }
            else if (_lx.IsWord("div"))
            {
                op = ArithOp.Div;
            }
            else if (_lx.IsWord("mod"))
            {
                op = ArithOp.Mod;
            }
            else if (_lx.IsWord("divby"))
            {
                throw ODataException.NotSupported("Operator 'divby'", _lx.Target);
            }
            else
            {
                return left;
            }

            _lx.Next();
            Count();
            left = MakeArith(op, left, ParseUnary());
        }
    }

    private Expr ParseUnary()
    {
        if (_lx.Kind != Tok.Minus)
        {
            return ParsePrimary();
        }

        _lx.Next();
        Enter();
        var operand = ParseUnary();
        _depth--;
        if (operand is LiteralExpr { IsNull: true })
        {
            return operand;
        }

        if (!operand.Type.IsNumeric)
        {
            throw _lx.Error("TypeError", $"Negation needs a numeric operand, not {operand.Type.Describe()}");
        }

        return new ArithExpr(ArithOp.Negate, operand, null, operand.Type with { IsPredicate = false });
    }

    /// <summary>A value used as a condition: a Boolean member or literal (null is unknown); anything else is a type error.</summary>
    private Expr Bool(Expr e)
    {
        if (e.Type.IsPredicate)
        {
            return e;
        }

        if (e is LiteralExpr literal)
        {
            if (literal.Value is { Kind: ValueKind.Boolean } v)
            {
                return new BoolLiteral(v.Boolean);
            }

            if (literal.IsNull)
            {
                return literal.NullOf is null or ValueKind.Boolean
                    ? new NullBoolLiteral()
                    : throw _lx.Error("TypeError", $"Expected a boolean expression, not a null {EdmTypes.Of(literal.NullOf.Value)}");
            }

            throw _lx.Error("TypeError", "Expected a boolean expression");
        }

        if (e.Type.IsValue && e.Type.Kind == ValueKind.Boolean && e.Type.Enum is null)
        {
            return new IsTrueExpr(e);
        }

        throw _lx.Error("TypeError", $"Expected a boolean expression, not {e.Type.Describe()}");
    }

    private Expr ParsePrimary()
    {
        Enter();
        try
        {
            Expr n;
            switch (_lx.Kind)
            {
                case Tok.LParen:
                    _lx.Next();
                    n = ParseOr();
                    _lx.Expect(Tok.RParen, "')'");
                    return n;
                case Tok.Str:
                    n = new LiteralExpr(SqlValue.Of(_lx.Str));
                    break;
                case Tok.Int:
                    n = new LiteralExpr(SqlValue.Of(_lx.Int));
                    break;
                case Tok.Dec:
                    n = new LiteralExpr(SqlValue.Of(_lx.Dec));
                    break;
                case Tok.Dbl:
                    n = new LiteralExpr(SqlValue.Of(_lx.Dbl));
                    break;
                case Tok.DateTimeOffset:
                    n = new LiteralExpr(SqlValue.Of(_lx.DateTimeOffset));
                    break;
                case Tok.Date:
                    n = new LiteralExpr(SqlValue.Of(_lx.Date));
                    break;
                case Tok.TimeOfDay:
                    n = new LiteralExpr(SqlValue.Of(_lx.Time));
                    break;
                case Tok.Guid:
                    n = new LiteralExpr(SqlValue.Of(_lx.Guid));
                    break;
                case Tok.Enum:
                    {
                        var enumType = FindEnum(_lx.EnumType) ?? throw _lx.Error("UnknownType", $"Enum type '{_lx.EnumType}' is not defined");
                        var value = enumType.Parse(_lx.Str) ?? throw _lx.Error("InvalidLiteral", $"'{_lx.Str}' is not a member of {enumType.FullName}");
                        n = new LiteralExpr(SqlValue.Of(value), enumType);
                        break;
                    }

                case Tok.Alias:
                    return ParseAlias();
                case Tok.Ident when _lx.IsWord("null"):
                    n = new LiteralExpr(null);
                    break;
                case Tok.Ident when _lx.IsWord("true") || _lx.IsWord("false"):
                    n = new LiteralExpr(SqlValue.Of(_lx.IsWord("true")));
                    break;
                case Tok.Ident when _lx.IsWord("INF") || _lx.IsWord("NaN"):
                    throw ODataException.NotSupported("The INF and NaN literals", _lx.Target);
                case Tok.Ident:
                    return ParsePath();
                default:
                    throw _lx.Error("SyntaxError", "Expected an operand");
            }

            _lx.Next();
            return n;
        }
        finally
        {
            _depth--;
        }
    }

    /// <summary>
    /// <c>@name</c>: the alias's value is parsed as an expression in the same scope. An alias without a value is null
    /// (OData 4.01 Part 2 §5.1.1.13). An alias value can't refer to another alias.
    /// </summary>
    private Expr ParseAlias()
    {
        var name = _lx.Str;
        if (_inAlias)
        {
            throw _lx.Error("SyntaxError", $"A parameter alias value can't refer to another alias ('@{name}')");
        }

        var outer = _lx;
        if (!_aliases.TryGetValue(name, out var text))
        {
            outer.Next();
            return new LiteralExpr(null);
        }

        _lx = new Lexer(text, "@" + name);
        _inAlias = true;
        Expr e;
        try
        {
            e = ParseOr();
            _lx.ExpectEnd();
        }
        finally
        {
            _lx = outer;
            _inAlias = false;
        }

        outer.Next();
        return e;
    }

    private ODataEnumType? FindEnum(string fullName)
    {
        foreach (var m in _scope.Members)
        {
            if (m.Enum?.FullName == fullName)
            {
                return m.Enum;
            }
        }

        if (_lambdas is not null)
        {
            for (var i = 0; i < _lambdas.Count; i++)
            {
                foreach (var m in _lambdas[i].Members)
                {
                    if (m.Enum?.FullName == fullName)
                    {
                        return m.Enum;
                    }
                }
            }
        }

        return null;
    }

    private Scope? FindLambda(string name)
    {
        if (_lambdas is null)
        {
            return null;
        }

        for (var i = 0; i < _lambdas.Count; i++)
        {
            if (_lambdas[i].LambdaVariable == name)
            {
                return _lambdas[i];
            }
        }

        return null;
    }

    private Expr ParsePath()
    {
        var pos = _lx.Start;
        var name = _lx.TakeIdentifier("a property name");
        if (_lx.Kind == Tok.LParen)
        {
            return ParseCall(name, pos);
        }

        if (name.Contains('.', StringComparison.Ordinal))
        {
            throw ODataException.NotSupported($"The qualified name '{name}' (type casts)", _lx.Target);
        }

        if (name is "$it" or "$root" or "$this")
        {
            throw ODataException.NotSupported(name, _lx.Target);
        }

        if (FindLambda(name) is { } lambda)
        {
            _lx.Expect(Tok.Slash, $"'/' after lambda variable '{name}'");
            var memberName = _lx.TakeIdentifier("a property name");
            if (lambda.Entity?.FindNavigation(memberName) is { } lambdaNav)
            {
                return NavigationPath(lambda, lambdaNav);
            }

            var lm = lambda.Find(memberName) ?? throw ODataParser.UnknownProperty(memberName, lambda, _lx.Target);
            if (_lx.Kind == Tok.Slash)
            {
                throw ODataException.NotSupported($"Path '{memberName}/…'", _lx.Target);
            }

            return new MemberExpr(lambda, lm);
        }

        // Unprefixed names refer to $it (the entity set's row), also inside a lambda.
        if (_scope.Entity?.FindNavigation(name) is { } nav)
        {
            // Inside a lambda, any/all over the row's own collection would read the whole collection again for every
            // element of the outer one (quadratic); only paths from a lambda variable correlate on the element.
            if (_lambdas is { Count: > 0 })
            {
                throw ODataException.NotSupported(
                    $"any/all over '{nav.Name}' inside a lambda that doesn't start from a lambda variable (write {_lambdas[^1].LambdaVariable}/…, not {nav.Name}/…)", _lx.Target);
            }

            return NavigationPath(_scope, nav);
        }

        var m = _scope.Find(name) ?? throw ODataParser.UnknownProperty(name, _scope, _lx.Target);
        if (_lx.Kind == Tok.Slash)
        {
            throw ODataException.NotSupported($"Path '{name}/…'", _lx.Target);
        }

        return new MemberExpr(_scope, m);
    }

    private AnyAllExpr NavigationPath(Scope outer, ODataNavigation nav)
    {
        _lx.Expect(Tok.Slash, $"'/' after navigation '{nav.Name}'");
        if (!nav.IsCollection)
        {
            throw ODataException.NotSupported($"Paths through the single-valued navigation '{nav.Name}' in a filter", _lx.Target);
        }

        return ParseAnyAll(outer, nav);
    }

    private AnyAllExpr ParseAnyAll(Scope outer, ODataNavigation nav)
    {
        bool isAll;
        if (_lx.IsWord("any"))
        {
            isAll = false;
        }
        else if (_lx.IsWord("all"))
        {
            isAll = true;
        }
        else if (_lx.IsWord("$count"))
        {
            throw ODataException.NotSupported($"{nav.Name}/$count", _lx.Target);
        }
        else
        {
            throw _lx.Error("SyntaxError", $"Expected any or all after '{nav.Name}/'");
        }

        _lx.Next();
        var lambdaDepth = _lambdas?.Count ?? 0;
        if (lambdaDepth + 1 > _limits.MaxAnyAllDepth)
        {
            throw _lx.Error("LimitExceeded", $"any/all nesting is limited to {_limits.MaxAnyAllDepth.ToString(CultureInfo.InvariantCulture)}");
        }

        if (++_budget.AnyAll > _limits.MaxAnyAllCount)
        {
            throw _lx.Error("LimitExceeded", $"The request has more than {_limits.MaxAnyAllCount.ToString(CultureInfo.InvariantCulture)} any/all operators in all (MaxAnyAllCount)");
        }

        _lx.Expect(Tok.LParen, "'('");
        if (_lx.Kind == Tok.RParen)
        {
            if (isAll)
            {
                throw _lx.Error("SyntaxError", "all() needs a lambda");
            }

            _lx.Next();
            return new AnyAllExpr(false, outer, nav, new Scope(nav.Target, nav.Target.Members, null, nav), null);
        }

        var variable = _lx.TakeIdentifier("a lambda variable");
        if (FindLambda(variable) is not null || variable.StartsWith('$') || variable.Contains('.', StringComparison.Ordinal))
        {
            throw _lx.Error("SyntaxError", $"Invalid lambda variable '{variable}'");
        }

        _lx.Expect(Tok.Colon, "':'");
        var lambda = new Scope(nav.Target, nav.Target.Members, variable, nav);
        (_lambdas ??= []).Add(lambda);
        var predicate = Bool(ParseOr());
        _lambdas.RemoveAt(_lambdas.Count - 1);
        _lx.Expect(Tok.RParen, "')'");
        return new AnyAllExpr(isAll, outer, nav, lambda, predicate);
    }

    private Expr ParseCall(string fn, int pos)
    {
        if (fn == "cast")
        {
            return ParseCast(pos);
        }

        if (!_functions.TryGetValue(fn, out var definition))
        {
            if (Array.IndexOf(_knownUnsupportedFunctions, fn) >= 0 || fn.Contains('.', StringComparison.Ordinal))
            {
                throw ODataException.NotSupported($"Function '{fn}'", _lx.Target);
            }

            throw ODataException.BadRequest("UnknownFunction", $"Unknown function '{fn}' (position {pos.ToString(CultureInfo.InvariantCulture)}).", _lx.Target);
        }

        // Nesting is bounded on its own: the SQL of a call nests its arguments (a subquery for indexof on SQL Server).
        if (++_callDepth > MaxFunctionDepth)
        {
            throw _lx.Error("LimitExceeded", $"Function calls are nested more than {MaxFunctionDepth.ToString(CultureInfo.InvariantCulture)} levels deep");
        }

        _lx.Next();   // '('
        var args = new List<Expr>();
        try
        {
            if (_lx.Kind != Tok.RParen)
            {
                while (true)
                {
                    args.Add(ParseOr());
                    if (_lx.Kind != Tok.Comma)
                    {
                        break;
                    }

                    _lx.Next();
                }
            }
        }
        finally
        {
            _callDepth--;
        }

        _lx.Expect(Tok.RParen, "')'");
        if (args.Count < definition.Min || args.Count > definition.Max)
        {
            throw _lx.Error("SyntaxError", $"{fn} takes {(definition.Min == definition.Max ? definition.Min.ToString(CultureInfo.InvariantCulture) : "2 or 3")} argument(s)");
        }

        foreach (var a in args)
        {
            if (a.Type.IsPredicate)
            {
                throw _lx.Error("TypeError", $"{fn} expects values, not a boolean expression");
            }
        }

        if (definition.Like is { } kind)
        {
            RequireString(fn, args[0]);
            if (args[1] is not LiteralExpr lit || (!lit.IsNull && !lit.Type.IsString) || lit.NullOf is { } of && of != ValueKind.String)
            {
                if (args[1].Type.IsString)
                {
                    throw ODataException.NotSupported($"{fn} with a non-literal second argument", _lx.Target);
                }

                throw _lx.Error("TypeError", $"{fn} expects a string as its second argument");
            }

            if (args[0] is LiteralExpr { IsNull: true })
            {
                return new NullBoolLiteral();
            }

            return new LikeExpr(kind, args[0], lit);
        }

        // A canonical function with a null argument is null (a typed cast(null, T) is still type-checked).
        if (args.Exists(a => a is LiteralExpr { IsNull: true }))
        {
            for (var i = 0; i < args.Count; i++)
            {
                if (args[i] is not LiteralExpr { IsNull: true, NullOf: null })
                {
                    CheckArgument(fn, definition.Arguments, i, args[i]);
                }
            }

            return new LiteralExpr(null);
        }

        for (var i = 0; i < args.Count; i++)
        {
            args[i] = CheckArgument(fn, definition.Arguments, i, args[i]);
        }

        var nullable = args.Exists(a => a.Type.Nullable);
        var resultKind = definition.Result ?? args[0].Type.Kind;
        return new FuncExpr(definition.Function, [.. args], new ExprType(false, resultKind, null, false, nullable));
    }

    /// <summary>The Edm primitive types a literal can be cast to, by name, with the kind of the literal the cast becomes.</summary>
    private static readonly Dictionary<string, ValueKind> _castTargets = new(StringComparer.Ordinal)
    {
        ["Edm.Boolean"] = ValueKind.Boolean,
        ["Edm.Byte"] = ValueKind.Byte,
        ["Edm.Int16"] = ValueKind.Int16,
        ["Edm.Int32"] = ValueKind.Int32,
        ["Edm.Int64"] = ValueKind.Int64,
        ["Edm.Single"] = ValueKind.Single,
        ["Edm.Double"] = ValueKind.Double,
        ["Edm.Decimal"] = ValueKind.Decimal,
        ["Edm.String"] = ValueKind.String,
        ["Edm.Guid"] = ValueKind.Guid,
        ["Edm.Date"] = ValueKind.DateOnly,
        ["Edm.TimeOfDay"] = ValueKind.TimeOnly,
        ["Edm.DateTimeOffset"] = ValueKind.DateTimeOffset,
    };

    /// <summary>
    /// <c>cast(literal, Edm.Type)</c>, folded here: no SQL CAST is written. The literal must already be of the type (the
    /// identity cast grid clients write, <c>cast(2026-12-11T00:00:00-08:00,Edm.DateTimeOffset)</c>), or an integer that
    /// fits an integer type or widens to Edm.Decimal, Edm.Double or Edm.Single, or a decimal that widens to Edm.Double;
    /// <c>cast(null, Edm.Type)</c> is null. The result is the literal the client could have written in the target type,
    /// so the comparison it takes part in treats it as one (a DateTimeOffset compared with a DateTime member is converted
    /// with the service's zone). Any other conversion is a 400 InvalidValue naming the cast; a cast of a member or an
    /// expression, the one-argument form (a cast of $it) and a cast to another type than an Edm primitive type are 400
    /// NotSupported. The type may be written as an identifier or, as some clients send it, in quotes.
    /// </summary>
    private LiteralExpr ParseCast(int pos)
    {
        // Nested like any call (the argument may be a cast itself).
        if (++_callDepth > MaxFunctionDepth)
        {
            throw _lx.Error("LimitExceeded", $"Function calls are nested more than {MaxFunctionDepth.ToString(CultureInfo.InvariantCulture)} levels deep");
        }

        Expr value;
        string typeName;
        try
        {
            _lx.Next();   // '('
            value = ParseOr();
            if (_lx.Kind == Tok.RParen)
            {
                throw ODataException.NotSupported("cast with one argument (a cast of $it)", _lx.Target);
            }

            _lx.Expect(Tok.Comma, "',' and a type name in cast");
            if (_lx.Kind == Tok.Str)
            {
                typeName = _lx.Str;
                _lx.Next();
            }
            else
            {
                typeName = _lx.TakeIdentifier("a type name in cast");
            }

            _lx.Expect(Tok.RParen, "')'");
        }
        finally
        {
            _callDepth--;
        }

        // -(5), -(-(5)): the negation of a number literal is that literal.
        value = FoldNegation(value);

        if (value is not LiteralExpr literal)
        {
            throw ODataException.NotSupported($"cast of a member or an expression to {typeName} (only a literal can be cast)", _lx.Target);
        }

        string At(string message) => $"{message} (position {pos.ToString(CultureInfo.InvariantCulture)}).";
        if (!_castTargets.TryGetValue(typeName, out var target))
        {
            throw typeName.StartsWith("Edm.", StringComparison.Ordinal)
                ? ODataException.BadRequest("InvalidValue", At($"cast to '{typeName}': not a type this service casts literals to"), _lx.Target)
                : ODataException.NotSupported($"cast to the type '{typeName}' (only Edm primitive types)", _lx.Target);
        }

        if (literal.Value is not { } v)
        {
            return new LiteralExpr(null) { NullOf = target };   // cast(null, T) is a null of T
        }

        var folded = literal.EnumType is null ? CastLiteral(v, target) : null;
        if (folded is { } result)
        {
            return new LiteralExpr(result);
        }

        var from = literal.EnumType?.FullName ?? EdmTypes.Of(v.Kind);
        throw ODataException.BadRequest("InvalidValue", At(v.Kind == ValueKind.Int64 && target is ValueKind.Byte or ValueKind.Int16 or ValueKind.Int32 or ValueKind.Single
            ? $"cast({from} literal, {typeName}) is not supported: {v.I64.ToString(CultureInfo.InvariantCulture)} isn't exactly an {typeName}"
            : $"cast({from} literal, {typeName}) is not supported; write the value as an {typeName} literal"), _lx.Target);
    }

    private static Expr FoldNegation(Expr e) =>
        e is ArithExpr { Op: ArithOp.Negate, Left: var inner } && FoldNegation(inner) is LiteralExpr { Value: { } n, EnumType: null } && Negated(n) is { } negated
            ? new LiteralExpr(negated)
            : e;

    /// <summary>Whether a float holds the integer exactly: at most 24 significant bits.</summary>
    private static bool FloatHolds(long n)
    {
        if (n == long.MinValue)
        {
            return true;   // -2^63
        }

        var a = (ulong)Math.Abs(n);
        return a == 0 || 64 - System.Numerics.BitOperations.LeadingZeroCount(a) - System.Numerics.BitOperations.TrailingZeroCount(a) <= 24;
    }

    private static SqlValue? Negated(SqlValue v) => v.Kind switch
    {
        ValueKind.Int64 when v.I64 != long.MinValue => SqlValue.Of(-v.I64),
        ValueKind.Decimal => SqlValue.Of(-v.Dec),
        ValueKind.Double => SqlValue.Of(-v.Dbl),
        _ => null,
    };

    /// <summary>
    /// The literal a cast becomes, as the lexer would have read it written in the target type (integers stay Edm.Int64
    /// literals once they fit, as an integer literal is), or null when the conversion isn't one of the supported ones.
    /// </summary>
    private static SqlValue? CastLiteral(SqlValue v, ValueKind target) => (v.Kind, target) switch
    {
        (ValueKind.Int64, ValueKind.Byte or ValueKind.Int16 or ValueKind.Int32 or ValueKind.Int64) => Integral(target, v.I64) is null ? null : v,
        (ValueKind.Int64, ValueKind.Decimal) => SqlValue.Of((decimal)v.I64),
        (ValueKind.Int64, ValueKind.Double) => SqlValue.Of((double)v.I64),
        // As Edm.Single only when a float holds it exactly (at most 24 significant bits); the value is then a floating
        // point literal, so arithmetic on it isn't integer arithmetic (cast(1,Edm.Single) div 2 is 0.5).
        (ValueKind.Int64, ValueKind.Single) => FloatHolds(v.I64) ? SqlValue.Of((double)v.I64) : null,
        (ValueKind.Double, ValueKind.Single) => float.IsFinite((float)v.Dbl) && (double)(float)v.Dbl == v.Dbl ? v : null,
        (ValueKind.Decimal, ValueKind.Double) => SqlValue.Of((double)v.Dec),
        (ValueKind.Decimal, ValueKind.Decimal) or (ValueKind.Double, ValueKind.Double) or (ValueKind.String, ValueKind.String)
            or (ValueKind.Boolean, ValueKind.Boolean) or (ValueKind.Guid, ValueKind.Guid) or (ValueKind.DateOnly, ValueKind.DateOnly)
            or (ValueKind.TimeOnly, ValueKind.TimeOnly) or (ValueKind.DateTimeOffset, ValueKind.DateTimeOffset) => v,
        _ => null,
    };

    private void RequireString(string fn, Expr e)
    {
        if (e is LiteralExpr { IsNull: true, NullOf: { } nullOf } && nullOf != ValueKind.String)
        {
            throw _lx.Error("TypeError", $"{fn} expects a string, not a null {EdmTypes.Of(nullOf)}");
        }

        if (!e.Type.IsString && e is not LiteralExpr { IsNull: true })
        {
            throw _lx.Error("TypeError", $"{fn} expects a string, not {e.Type.Describe()}");
        }
    }

    /// <summary>Checks one argument of a value function; integer literals are narrowed to Edm.Int32 where expected.</summary>
    private Expr CheckArgument(string fn, Arguments rule, int index, Expr arg)
    {
        var t = arg is LiteralExpr { IsNull: true, NullOf: { } nullOf }
            ? new ExprType(false, nullOf, null, false, true)
            : arg.Type;
        switch (rule)
        {
            case Arguments.Strings:
            case Arguments.StringThenIntegers when index == 0:
                RequireString(fn, arg);
                return arg;
            case Arguments.StringThenIntegers:
                if (!t.IsIntegral)
                {
                    throw _lx.Error("TypeError", $"{fn} expects an integer, not {t.Describe()}");
                }

                if (arg is LiteralExpr { Value: { } v })
                {
                    return v.I64 is >= int.MinValue and <= int.MaxValue
                        ? new LiteralExpr(SqlValue.Of((int)v.I64))
                        : throw _lx.Error("InvalidLiteral", $"{fn}'s position and length must be Edm.Int32 values");
                }

                return arg;
            case Arguments.Date:
                if (!t.IsValue || t.Enum is not null || t.Kind is not (ValueKind.DateTimeOffset or ValueKind.DateTime or ValueKind.DateOnly))
                {
                    throw _lx.Error("TypeError", $"{fn} expects an Edm.DateTimeOffset or Edm.Date value, not {t.Describe()}");
                }

                return arg;
            case Arguments.Time:
                if (!t.IsValue || t.Enum is not null || t.Kind is not (ValueKind.DateTimeOffset or ValueKind.DateTime or ValueKind.TimeOnly))
                {
                    throw _lx.Error("TypeError", $"{fn} expects an Edm.DateTimeOffset or Edm.TimeOfDay value, not {t.Describe()}");
                }

                return arg;
            case Arguments.DateTime:
                if (!t.IsValue || t.Enum is not null || t.Kind is not (ValueKind.DateTimeOffset or ValueKind.DateTime))
                {
                    throw _lx.Error("TypeError", $"{fn} expects an Edm.DateTimeOffset value, not {t.Describe()}");
                }

                return arg;
            case Arguments.Number:
                if (!t.IsNumeric)
                {
                    throw _lx.Error("TypeError", $"{fn} expects a number, not {t.Describe()}");
                }

                return arg;
            default:
                return arg;
        }
    }

    private InExpr ParseIn(Expr left)
    {
        if (!left.Type.IsValue)
        {
            throw _lx.Error("TypeError", "'in' needs a value on the left");
        }

        _lx.Expect(Tok.LParen, "'(' after in");
        var items = new List<LiteralExpr>();
        if (_lx.Kind != Tok.RParen)
        {
            while (true)
            {
                var item = ParsePrimary();
                if (item is not LiteralExpr lit)
                {
                    throw ODataException.NotSupported("'in' with values other than literals", _lx.Target);
                }

                items.Add(Coerce(lit, left.Type));   // each item is a node of the request's budget (MaxNodeCount)

                if (_lx.Kind != Tok.Comma)
                {
                    break;
                }

                _lx.Next();
            }
        }

        _lx.Expect(Tok.RParen, "')'");
        return new InExpr(left, [.. items]);
    }

    private Expr ParseHas(Expr left)
    {
        var right = ParseUnary();
        if (left.Type.Enum is not { } enumType || !left.Type.IsValue)
        {
            throw _lx.Error("TypeError", "'has' needs an enum value on the left");
        }

        if (right is not LiteralExpr lit)
        {
            throw ODataException.NotSupported("'has' with a non-literal right operand", _lx.Target);
        }

        if (lit.IsNull)
        {
            if (lit.NullOf is not null)
            {
                throw _lx.Error("TypeError", $"'has' needs a literal of enum type {enumType.FullName}");
            }

            return new NullBoolLiteral();
        }

        return new HasExpr(left, Coerce(lit, left.Type));
    }

    private Expr MakeArith(ArithOp op, Expr left, Expr right)
    {
        var name = op.ToString().ToLowerInvariant();
        if (left.Type.IsPredicate || right.Type.IsPredicate)
        {
            throw _lx.Error("TypeError", $"'{name}' needs numeric operands, not boolean expressions");
        }

        foreach (var side in new[] { left, right })
        {
            if (side is not LiteralExpr { IsNull: true } && !side.Type.IsNumeric)
            {
                throw _lx.Error("TypeError", $"'{name}' needs numeric operands, not {side.Type.Describe()}");
            }

            if (side is LiteralExpr { NullOf: { } of } && !Kinds.IsNumeric(of))
            {
                throw _lx.Error("TypeError", $"'{name}' needs numeric operands, not a null {EdmTypes.Of(of)}");
            }
        }

        if (left is LiteralExpr { IsNull: true } || right is LiteralExpr { IsNull: true })
        {
            return new LiteralExpr(null);   // arithmetic with null is null
        }

        if (left is LiteralExpr ll && right is not LiteralExpr)
        {
            left = Coerce(ll, right.Type);
        }
        else if (right is LiteralExpr rl && left is not LiteralExpr)
        {
            right = Coerce(rl, left.Type);
        }

        var kind = Kinds.Promote(left.Type.Kind, right.Type.Kind);
        if (op == ArithOp.Mod && kind is ValueKind.Double or ValueKind.Single)
        {
            throw ODataException.NotSupported($"'mod' on {EdmTypes.Of(kind)}", _lx.Target);
        }

        if (op is ArithOp.Div or ArithOp.Mod && right is LiteralExpr { Value: { } divisor } && IsZero(divisor))
        {
            throw _lx.Error("InvalidLiteral", "Division by zero");
        }

        return new ArithExpr(op, left, right, new ExprType(false, kind, null, false, left.Type.Nullable || right.Type.Nullable));
    }

    private static bool IsZero(SqlValue v) => v.Kind switch
    {
        ValueKind.Decimal => v.Dec == 0,
        ValueKind.Single or ValueKind.Double => v.Dbl == 0,
        _ => v.I64 == 0,
    };

    private CompareExpr MakeCompare(Expr left, CmpOp op, Expr right)
    {
        if (left.Type.IsPredicate || right.Type.IsPredicate)
        {
            throw ODataException.NotSupported("Comparing boolean expressions", _lx.Target);
        }

        if (left is LiteralExpr && right is not LiteralExpr)
        {
            (left, right) = (right, left);
            op = op switch { CmpOp.Gt => CmpOp.Lt, CmpOp.Ge => CmpOp.Le, CmpOp.Lt => CmpOp.Gt, CmpOp.Le => CmpOp.Ge, _ => op };
        }

        if (right is LiteralExpr lit)
        {
            if (left is LiteralExpr { IsNull: true } nullLeft && lit.IsNull)
            {
                if (nullLeft.NullOf is { } a && lit.NullOf is { } b
                    && !Compatible(new ExprType(false, a, null, false, true), new ExprType(false, b, null, false, true)))
                {
                    throw _lx.Error("TypeError", $"Cannot compare a null {EdmTypes.Of(a)} with a null {EdmTypes.Of(b)}");
                }

                return new CompareExpr(left, op, right);
            }

            if (left is LiteralExpr { IsNull: true } typedNull)
            {
                CheckNullOf(typedNull, lit.Type);
                (left, right) = (right, left);
                op = op switch { CmpOp.Gt => CmpOp.Lt, CmpOp.Ge => CmpOp.Le, CmpOp.Lt => CmpOp.Gt, CmpOp.Le => CmpOp.Ge, _ => op };
                return new CompareExpr(left, op, right);
            }

            return new CompareExpr(left, op, Coerce(lit, left.Type));
        }

        var lt = left.Type;
        var rt = right.Type;
        if (!Compatible(lt, rt))
        {
            throw _lx.Error("TypeError", $"Cannot compare {lt.Describe()} with {rt.Describe()}");
        }

        if (_zone is not null && IsWallClock(lt) != IsWallClock(rt) && IsInstant(lt) != IsInstant(rt))
        {
            // A DateTime member holds wall-clock time in the service's zone: now() becomes the database's current time in
            // that zone; another DateTimeOffset value would have to be converted on every row (Microsoft.AspNetCore.OData
            // refuses this comparison too).
            if (left is FuncExpr { Function: ScalarFunction.Now })
            {
                left = LocalNow(left.Type.Nullable);
            }
            else if (right is FuncExpr { Function: ScalarFunction.Now })
            {
                right = LocalNow(right.Type.Nullable);
            }
            else
            {
                throw ODataException.NotSupported($"Comparing a DateTime member (local time in {_zone.Zone.Id}) with an Edm.DateTimeOffset value other than a literal or now()", _lx.Target);
            }
        }

        return new CompareExpr(left, op, right);
    }

    private static bool IsWallClock(ExprType t) => t.IsValue && t.Enum is null && t.Kind == ValueKind.DateTime;

    private static bool IsInstant(ExprType t) => t.IsValue && t.Enum is null && t.Kind == ValueKind.DateTimeOffset;

    /// <summary>
    /// now() as the service zone's wall-clock time: the database server's clock in the zone (the composer adds the zone's
    /// current offset to it, or keeps now() for a column that holds instants).
    /// </summary>
    private static FuncExpr LocalNow(bool nullable) => new(ScalarFunction.LocalNow, [], new ExprType(false, ValueKind.DateTime, null, false, nullable));

    private static bool Compatible(ExprType a, ExprType b)
    {
        if (a.Enum is not null || b.Enum is not null)
        {
            return a.Enum?.FullName == b.Enum?.FullName;
        }

        if (a.IsNumeric && b.IsNumeric)
        {
            return true;
        }

        if (a.Kind is ValueKind.DateTimeOffset or ValueKind.DateTime && b.Kind is ValueKind.DateTimeOffset or ValueKind.DateTime)
        {
            return true;
        }

        return a.Kind == b.Kind;
    }

    /// <summary>cast(null, T) is a null of T: usable only where T is.</summary>
    private void CheckNullOf(LiteralExpr literal, ExprType other)
    {
        if (literal.NullOf is { } of && !Compatible(other, new ExprType(false, of, null, false, true)))
        {
            throw _lx.Error("TypeError", $"Cannot compare {other.Describe()} with a null {EdmTypes.Of(of)}");
        }
    }

    /// <summary>Converts a literal to the other operand's type when that is lossless, so the parameter matches the column.</summary>
    private LiteralExpr Coerce(LiteralExpr lit, ExprType target)
    {
        if (lit.Value is not { } v)
        {
            CheckNullOf(lit, target);
            return lit;   // null
        }

        if (target.Enum is { } enumType)
        {
            long? value = null;
            if (lit.EnumType is not null)
            {
                value = lit.EnumType.FullName == enumType.FullName ? v.I64 : throw _lx.Error("TypeError", $"Expected a literal of enum type {enumType.FullName}, not of {lit.EnumType.FullName}");
            }
            else if (v.Kind == ValueKind.String)
            {
                value = enumType.Parse(v.Str!) ?? throw _lx.Error("InvalidLiteral", $"'{v.Str}' is not a member of {enumType.FullName}");
            }
            else
            {
                throw _lx.Error("TypeError", $"Expected a literal of enum type {enumType.FullName}");
            }

            return new LiteralExpr(Integral(target.Kind, value.Value) ?? SqlValue.Of(value.Value), enumType);
        }

        if (lit.EnumType is not null)
        {
            throw _lx.Error("TypeError", $"Cannot compare {target.Describe()} with a literal of enum type {lit.EnumType.FullName}");
        }

        var result = (target.Kind, v.Kind) switch
        {
            (ValueKind.Byte or ValueKind.Int16 or ValueKind.Int32 or ValueKind.Int64, ValueKind.Int64) => Integral(target.Kind, v.I64) ?? v,
            (ValueKind.Byte or ValueKind.Int16 or ValueKind.Int32 or ValueKind.Int64, ValueKind.Decimal or ValueKind.Double) => v,
            (ValueKind.Decimal, ValueKind.Int64) => SqlValue.Of((decimal)v.I64),
            (ValueKind.Decimal, ValueKind.Decimal or ValueKind.Double) => v,
            (ValueKind.Double, ValueKind.Int64) => SqlValue.Of((double)v.I64),
            (ValueKind.Double, ValueKind.Decimal) => SqlValue.Of((double)v.Dec),
            (ValueKind.Double, ValueKind.Double) => v,
            (ValueKind.Single, ValueKind.Int64) => SqlValue.Of((float)v.I64),
            (ValueKind.Single, ValueKind.Decimal) => SqlValue.Of((float)v.Dec),

            // A double beyond Edm.Single's range stays a double: as a float it would be infinite.
            (ValueKind.Single, ValueKind.Double) => float.IsFinite((float)v.Dbl) ? SqlValue.Of((float)v.Dbl) : v,
            // With a zone the instant is kept too: a column that holds instants (timestamptz) is compared with it.
            (ValueKind.DateTime, ValueKind.DateTimeOffset) when _zone is { } zone => SqlValue.Of(zone.ToWallClock(v.Time)),
            (ValueKind.DateTime, ValueKind.DateTimeOffset) => SqlValue.Of(v.Time.UtcDateTime),
            (ValueKind.DateTimeOffset, ValueKind.DateOnly) or (ValueKind.DateTime, ValueKind.DateOnly) =>
                throw _lx.Error("TypeError", $"Cannot compare {target.Describe()} with an Edm.Date literal; use a DateTimeOffset such as {v.DateOnly.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}T00:00:00Z"),
            (ValueKind.Guid, ValueKind.String) => throw _lx.Error("TypeError", "Write an Edm.Guid literal without quotes"),
            var (t, k) when t == k => v,
            _ => throw _lx.Error("TypeError", $"Cannot compare {target.Describe()} with an {EdmTypes.Of(v.Kind)} literal"),
        };
        return target.Kind == ValueKind.DateTime && v.Kind == ValueKind.DateTimeOffset && _zone is not null
            ? new LiteralExpr(result) { Instant = v.Time }
            : new LiteralExpr(result);
    }

    /// <summary>The integer in <paramref name="kind"/> when it fits, else null (the literal then keeps Edm.Int64).</summary>
    private static SqlValue? Integral(ValueKind kind, long value) => kind switch
    {
        ValueKind.Byte when value is >= byte.MinValue and <= byte.MaxValue => SqlValue.Of((byte)value),
        ValueKind.Int16 when value is >= short.MinValue and <= short.MaxValue => SqlValue.Of((short)value),
        ValueKind.Int32 when value is >= int.MinValue and <= int.MaxValue => SqlValue.Of((int)value),
        ValueKind.Int64 => SqlValue.Of(value),
        _ => null,
    };
}
