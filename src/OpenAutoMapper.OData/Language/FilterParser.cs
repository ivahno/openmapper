using System.Globalization;
using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.OData.Language;

/// <summary>
/// One request's expression budget (ADR 0004 D8): nodes (<see cref="ODataLimits.MaxNodeCount"/>) and any/all operators
/// (<see cref="ODataLimits.MaxAnyAllCount"/>) are counted over $filter, every $apply step, every $expand option at every
/// level and every expansion of a parameter alias together, so spreading an expression over options asks no more.
/// </summary>
internal sealed class ExpressionBudget(ODataLimits limits)
{
    public ODataLimits Limits { get; } = limits;

    public int Nodes { get; set; }

    public int AnyAll { get; set; }
}

/// <summary>
/// Recursive descent over OData's precedence: or &lt; and &lt; not &lt; comparison (eq ne gt ge lt le in has) &lt;
/// additive (add sub) &lt; multiplicative (mul div mod) &lt; unary minus &lt; primary. Every node is counted against the
/// request's <see cref="ExpressionBudget"/> and nesting is bounded, so no input can exhaust the stack.
/// </summary>
internal sealed class FilterParser
{
    private const int MaxDepth = 64;

    private static readonly string[] _knownUnsupportedFunctions =
    [
        "matchesPattern", "fractionalseconds", "totalseconds", "totaloffsetminutes", "mindatetime", "maxdatetime",
        "cast", "isof", "hassubset", "hassubsequence", "case", "geo.distance", "geo.intersects", "geo.length",
    ];

    private readonly Scope _scope;
    private readonly ExpressionBudget _budget;
    private readonly ODataLimits _limits;
    private readonly IReadOnlyDictionary<string, string> _aliases;
    private readonly List<Scope> _lambdas = [];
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
        _aliases = aliases;
    }

    public Expr ParseBoolExpr() => Bool(ParseOr());

    private void Count()
    {
        if (++_budget.Nodes > _limits.MaxNodeCount)
        {
            throw _lx.Error("LimitExceeded", $"The request's expressions have more than {_limits.MaxNodeCount.ToString(CultureInfo.InvariantCulture)} nodes in all (MaxNodeCount covers $filter, $apply, $expand and parameter aliases together)");
        }
    }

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
            return literal.Value is { Kind: ValueKind.Boolean } v ? new BoolLiteral(v.Boolean)
                : literal.IsNull ? new NullBoolLiteral()
                : throw _lx.Error("TypeError", "Expected a boolean expression");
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
                    var value = EnumValue(enumType, _lx.Str) ?? throw _lx.Error("InvalidLiteral", $"'{_lx.Str}' is not a member of {enumType.FullName}");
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
        foreach (var scope in _lambdas.Prepend(_scope))
        {
            foreach (var e in scope.Entity?.Enums ?? [])
            {
                if (e.FullName == fullName)
                {
                    return e;
                }
            }

            foreach (var m in scope.Members)
            {
                if (m.Enum?.FullName == fullName)
                {
                    return m.Enum;
                }
            }
        }

        return null;
    }

    /// <summary>The value of 'Member', 'A,B' (flags, or-ed) or '2' (a number that is a member value), or null.</summary>
    internal static long? EnumValue(ODataEnumType type, string text)
    {
        long value = 0;
        var any = false;
        foreach (var part in text.Split(','))
        {
            var item = part.Trim();
            long? v = type.ValueOf(item);
            if (v is null && long.TryParse(item, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) && type.NameOf(number) is not null)
            {
                v = number;
            }

            if (v is null)
            {
                return null;
            }

            value |= v.Value;
            any = true;
        }

        return any ? value : null;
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

        if (_lambdas.Find(l => l.LambdaVariable == name) is { } lambda)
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
            if (_lambdas.Count > 0)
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
        if (_lambdas.Count + 1 > _limits.MaxAnyAllDepth)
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
            return new AnyAllExpr(false, outer, nav, new Scope(nav.Target, nav.Target.Members, null, outer, nav), null);
        }

        var variable = _lx.TakeIdentifier("a lambda variable");
        if (_lambdas.Exists(l => l.LambdaVariable == variable) || variable.StartsWith('$') || variable.Contains('.', StringComparison.Ordinal))
        {
            throw _lx.Error("SyntaxError", $"Invalid lambda variable '{variable}'");
        }

        _lx.Expect(Tok.Colon, "':'");
        var lambda = new Scope(nav.Target, nav.Target.Members, variable, outer, nav);
        _lambdas.Add(lambda);
        var predicate = Bool(ParseOr());
        _lambdas.RemoveAt(_lambdas.Count - 1);
        _lx.Expect(Tok.RParen, "')'");
        return new AnyAllExpr(isAll, outer, nav, lambda, predicate);
    }

    private Expr ParseCall(string fn, int pos)
    {
        var arity = fn switch
        {
            "contains" or "startswith" or "endswith" or "indexof" or "concat" => (2, 2),
            "tolower" or "toupper" or "trim" or "length" or "year" or "month" or "day" or "hour" or "minute" or "second"
                or "date" or "time" or "round" or "floor" or "ceiling" => (1, 1),
            "substring" => (2, 3),
            "now" => (0, 0),
            _ => (-1, -1),
        };
        if (arity.Item1 < 0)
        {
            if (Array.IndexOf(_knownUnsupportedFunctions, fn) >= 0 || fn.Contains('.', StringComparison.Ordinal))
            {
                throw ODataException.NotSupported($"Function '{fn}'", _lx.Target);
            }

            throw ODataException.BadRequest("UnknownFunction", $"Unknown function '{fn}' (position {pos.ToString(CultureInfo.InvariantCulture)}).", _lx.Target);
        }

        // Nesting is bounded on its own: the SQL of a call nests its arguments (a subquery for indexof on SQL Server).
        if (++_callDepth > _limits.MaxFunctionDepth)
        {
            throw _lx.Error("LimitExceeded", $"Function calls are nested more than {_limits.MaxFunctionDepth.ToString(CultureInfo.InvariantCulture)} levels deep (MaxFunctionDepth)");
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
        if (args.Count < arity.Item1 || args.Count > arity.Item2)
        {
            throw _lx.Error("SyntaxError", $"{fn} takes {(arity.Item1 == arity.Item2 ? arity.Item1.ToString(CultureInfo.InvariantCulture) : "2 or 3")} argument(s)");
        }

        foreach (var a in args)
        {
            if (a.Type.IsPredicate)
            {
                throw _lx.Error("TypeError", $"{fn} expects values, not a boolean expression");
            }
        }

        if (fn is "contains" or "startswith" or "endswith")
        {
            var kind = fn switch { "contains" => LikeKind.Contains, "startswith" => LikeKind.StartsWith, _ => LikeKind.EndsWith };
            RequireString(fn, args[0]);
            if (args[1] is not LiteralExpr lit || (!lit.IsNull && !lit.Type.IsString))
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

        // A canonical function with a null argument is null.
        if (args.Exists(a => a is LiteralExpr { IsNull: true }))
        {
            foreach (var a in args)
            {
                if (a is not LiteralExpr { IsNull: true })
                {
                    CheckArgument(fn, args.IndexOf(a), a);
                }
            }

            return new LiteralExpr(null);
        }

        for (var i = 0; i < args.Count; i++)
        {
            args[i] = CheckArgument(fn, i, args[i]);
        }

        var nullable = args.Exists(a => a.Type.Nullable);
        var function = fn switch
        {
            "tolower" => ScalarFunction.ToLower,
            "toupper" => ScalarFunction.ToUpper,
            "trim" => ScalarFunction.Trim,
            "length" => ScalarFunction.Length,
            "indexof" => ScalarFunction.IndexOf,
            "substring" => ScalarFunction.Substring,
            "concat" => ScalarFunction.Concat,
            "year" => ScalarFunction.Year,
            "month" => ScalarFunction.Month,
            "day" => ScalarFunction.Day,
            "hour" => ScalarFunction.Hour,
            "minute" => ScalarFunction.Minute,
            "second" => ScalarFunction.Second,
            "date" => ScalarFunction.Date,
            "time" => ScalarFunction.Time,
            "now" => ScalarFunction.Now,
            "round" => ScalarFunction.Round,
            "floor" => ScalarFunction.Floor,
            _ => ScalarFunction.Ceiling,
        };
        var resultKind = function switch
        {
            ScalarFunction.Length or ScalarFunction.IndexOf or ScalarFunction.Year or ScalarFunction.Month or ScalarFunction.Day
                or ScalarFunction.Hour or ScalarFunction.Minute or ScalarFunction.Second => ValueKind.Int32,
            ScalarFunction.Date => ValueKind.DateOnly,
            ScalarFunction.Time => ValueKind.TimeOnly,
            ScalarFunction.Now => ValueKind.DateTimeOffset,
            ScalarFunction.Round or ScalarFunction.Floor or ScalarFunction.Ceiling => args[0].Type.Kind,
            _ => ValueKind.String,
        };
        return new FuncExpr(function, [.. args], new ExprType(false, resultKind, null, false, nullable));
    }

    private void RequireString(string fn, Expr e)
    {
        if (!e.Type.IsString && e is not LiteralExpr { IsNull: true })
        {
            throw _lx.Error("TypeError", $"{fn} expects a string, not {e.Type.Describe()}");
        }
    }

    /// <summary>Checks one argument of a value function; integer literals are narrowed to Edm.Int32 where expected.</summary>
    private Expr CheckArgument(string fn, int index, Expr arg)
    {
        var t = arg.Type;
        switch (fn)
        {
            case "tolower" or "toupper" or "trim" or "length" or "indexof" or "concat":
            case "substring" when index == 0:
                RequireString(fn, arg);
                return arg;
            case "substring":
                if (!t.IsIntegral)
                {
                    throw _lx.Error("TypeError", $"substring expects an integer, not {t.Describe()}");
                }

                if (arg is LiteralExpr { Value: { } v })
                {
                    return v.I64 is >= int.MinValue and <= int.MaxValue
                        ? new LiteralExpr(SqlValue.Of((int)v.I64))
                        : throw _lx.Error("InvalidLiteral", "substring's position and length must be Edm.Int32 values");
                }

                return arg;
            case "year" or "month" or "day":
                if (!t.IsValue || t.Enum is not null || t.Kind is not (ValueKind.DateTimeOffset or ValueKind.DateTime or ValueKind.DateOnly))
                {
                    throw _lx.Error("TypeError", $"{fn} expects an Edm.DateTimeOffset or Edm.Date value, not {t.Describe()}");
                }

                return arg;
            case "hour" or "minute" or "second":
                if (!t.IsValue || t.Enum is not null || t.Kind is not (ValueKind.DateTimeOffset or ValueKind.DateTime or ValueKind.TimeOnly))
                {
                    throw _lx.Error("TypeError", $"{fn} expects an Edm.DateTimeOffset or Edm.TimeOfDay value, not {t.Describe()}");
                }

                return arg;
            case "date" or "time":
                if (!t.IsValue || t.Enum is not null || t.Kind is not (ValueKind.DateTimeOffset or ValueKind.DateTime))
                {
                    throw _lx.Error("TypeError", $"{fn} expects an Edm.DateTimeOffset value, not {t.Describe()}");
                }

                return arg;
            default: // round floor ceiling
                if (!t.IsNumeric)
                {
                    throw _lx.Error("TypeError", $"{fn} expects a number, not {t.Describe()}");
                }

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

                items.Add(Coerce(lit, left.Type));
                if (items.Count > _limits.MaxInItems)
                {
                    throw _lx.Error("LimitExceeded", $"'in' accepts at most {_limits.MaxInItems.ToString(CultureInfo.InvariantCulture)} items");
                }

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
            if (left is LiteralExpr { IsNull: true } && lit.IsNull)
            {
                return new CompareExpr(left, op, right);
            }

            if (left is LiteralExpr { IsNull: true })
            {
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

        return new CompareExpr(left, op, right);
    }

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

    /// <summary>Converts a literal to the other operand's type when that is lossless, so the parameter matches the column.</summary>
    private LiteralExpr Coerce(LiteralExpr lit, ExprType target)
    {
        if (lit.Value is not { } v)
        {
            return lit;   // null
        }

        if (target.Enum is { } enumType)
        {
            long? value = null;
            if (lit.EnumType is not null)
            {
                value = lit.EnumType.FullName == enumType.FullName ? v.I64 : throw _lx.Error("TypeError", $"Expected a {enumType.FullName} literal, not {lit.EnumType.FullName}");
            }
            else if (v.Kind == ValueKind.String)
            {
                value = EnumValue(enumType, v.Str!) ?? throw _lx.Error("InvalidLiteral", $"'{v.Str}' is not a member of {enumType.FullName}");
            }
            else
            {
                throw _lx.Error("TypeError", $"Expected a {enumType.FullName} literal");
            }

            return new LiteralExpr(Integral(target.Kind, value.Value) ?? SqlValue.Of(value.Value), enumType);
        }

        if (lit.EnumType is not null)
        {
            throw _lx.Error("TypeError", $"Cannot compare {target.Describe()} with a {lit.EnumType.FullName} literal");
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
            (ValueKind.DateTime, ValueKind.DateTimeOffset) => SqlValue.Of(v.Time.UtcDateTime),
            (ValueKind.DateTimeOffset, ValueKind.DateOnly) or (ValueKind.DateTime, ValueKind.DateOnly) =>
                throw _lx.Error("TypeError", $"Cannot compare {target.Describe()} with an Edm.Date literal; use a DateTimeOffset such as {v.DateOnly.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}T00:00:00Z"),
            (ValueKind.Guid, ValueKind.String) => throw _lx.Error("TypeError", "Write an Edm.Guid literal without quotes"),
            var (t, k) when t == k => v,
            _ => throw _lx.Error("TypeError", $"Cannot compare {target.Describe()} with an {EdmTypes.Of(v.Kind)} literal"),
        };
        return new LiteralExpr(result);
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

/// <summary>The null predicate: neither true nor false (so <c>not</c> of it is null too).</summary>
internal sealed class NullBoolLiteral : Expr
{
    public override ExprType Type => ExprType.Predicate;
}

/// <summary>A Boolean value used as a condition: null when the value is null.</summary>
internal sealed class IsTrueExpr(Expr value) : Expr
{
    public Expr Value { get; } = value;

    public override ExprType Type => ExprType.Predicate;
}
