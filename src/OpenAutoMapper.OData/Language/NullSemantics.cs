using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.OData.Language;

// ADR 0004 D7: OData's null rules made explicit before translation, the same for every provider.
//   eq/ne treat null as a value; gt/lt with a null operand are false; ge/le are false when exactly one operand is null
//   and true when both are; and/or/not are three-valued;
//   a canonical function (and arithmetic) with a null argument is null; $filter keeps only rows whose expression is true.
// Every boolean node is lowered to two predicates, "is true" (T) and "is false" (F), each two-valued in SQL (no
// UNKNOWN: nullable operands get IS NULL / IS NOT NULL guards). `not` swaps them. So not(Total gt 5) keeps null
// totals (F of gt holds for null), while not(contains(Note,'x')) drops null notes (contains on null is neither).

/// <summary>A two-valued SQL predicate.</summary>
internal abstract class Pred;

internal sealed class PConst(bool value) : Pred
{
    public bool Value { get; } = value;
}

internal sealed class PAnd(Pred[] items) : Pred
{
    public Pred[] Items { get; } = items;
}

internal sealed class POr(Pred[] items) : Pred
{
    public Pred[] Items { get; } = items;
}

/// <summary>Only ever applied to a two-valued predicate.</summary>
internal sealed class PNot(Pred inner) : Pred
{
    public Pred Inner { get; } = inner;
}

internal sealed class PIsNull(VExpr operand, bool negated) : Pred
{
    public VExpr Operand { get; } = operand;

    public bool Negated { get; } = negated;
}

/// <summary>A comparison whose operands are known non-null wherever it is evaluated (the guards precede it).</summary>
internal sealed class PCompare(VExpr left, CmpOp op, VExpr right) : Pred
{
    public VExpr Left { get; } = left;

    public CmpOp Op { get; } = op;

    public VExpr Right { get; } = right;
}

internal sealed class PLike(VExpr target, LikeKind kind, string literal, bool negated) : Pred
{
    public VExpr Target { get; } = target;

    public LikeKind Kind { get; } = kind;

    public string Literal { get; } = literal;

    public bool Negated { get; } = negated;
}

internal sealed class PIn(VExpr target, VLiteral[] items, bool negated) : Pred
{
    public VExpr Target { get; } = target;

    public VLiteral[] Items { get; } = items;

    public bool Negated { get; } = negated;
}

/// <summary>[NOT] EXISTS over the navigation's child source, correlated on the declared keys.</summary>
internal sealed class PExists(AnyAllExpr source, Pred where, bool negated) : Pred
{
    public AnyAllExpr Source { get; } = source;

    public Pred Where { get; } = where;

    public bool Negated { get; } = negated;
}

/// <summary>A value: a column, a non-null literal, a function of values, or arithmetic.</summary>
internal abstract class VExpr
{
    public abstract bool Nullable { get; }

    public abstract ValueKind Kind { get; }
}

/// <summary>A column; nullable when the member or the source's column can hold null.</summary>
internal sealed class VMember(Scope scope, ODataMember member, bool nullable) : VExpr
{
    public Scope Scope { get; } = scope;

    public ODataMember Member { get; } = member;

    public override bool Nullable { get; } = nullable;

    public override ValueKind Kind => Member.Kind;
}

internal sealed class VLiteral(LiteralExpr literal) : VExpr
{
    public LiteralExpr Literal { get; } = literal;

    public override bool Nullable => false;

    public override ValueKind Kind => Literal.Value!.Value.Kind;
}

internal sealed class VFunc(ScalarFunction function, VExpr[] arguments, ValueKind kind, bool nullable) : VExpr
{
    public ScalarFunction Function { get; } = function;

    public VExpr[] Arguments { get; } = arguments;

    public override bool Nullable { get; } = nullable;

    public override ValueKind Kind { get; } = kind;
}

internal sealed class VArith(ArithOp op, VExpr left, VExpr? right, ValueKind kind, bool nullable) : VExpr
{
    public ArithOp Op { get; } = op;

    public VExpr Left { get; } = left;

    public VExpr? Right { get; } = right;

    public override bool Nullable { get; } = nullable;

    public override ValueKind Kind { get; } = kind;
}

/// <summary>Whether a member can be null where it is read: the C# member's nullability or the column's (a column read
/// through a CTE or an expression may be described as nullable).</summary>
internal delegate bool Nullability(Scope scope, ODataMember member);

internal static class NullSemantics
{
    private static readonly PConst _true = new(true);
    private static readonly PConst _false = new(false);

    /// <summary>The predicate for $filter: rows where the expression is true (false and null are omitted).</summary>
    public static Pred WhenTrue(Expr e, Nullability nullability) => Lower(e, nullability).T;

    private static (Pred T, Pred F) Lower(Expr e, Nullability n)
    {
        switch (e)
        {
            case BoolLiteral b:
                return b.Value ? (_true, _false) : (_false, _true);
            case NullBoolLiteral:
                return (_false, _false);
            case LogicalExpr l:
                {
                    var (lt, lf) = Lower(l.Left, n);
                    var (rt, rf) = Lower(l.Right, n);
                    return l.IsOr ? (Or(lt, rt), And(lf, rf)) : (And(lt, rt), Or(lf, rf));
                }

            case NotExpr not:
                {
                    var (t, f) = Lower(not.Inner, n);
                    return (f, t);
                }

            case CompareExpr c:
                return Compare(c, n);
            case LikeExpr like:
                {
                    if (like.Pattern.IsNull)
                    {
                        return (_false, _false);   // contains(x, null) is null
                    }

                    var target = Value(like.Target, n);
                    var guard = NotNull(target);
                    var s = like.Pattern.Value!.Value.Str!;
                    return (And(guard, new PLike(target, like.Kind, s, false)), And(guard, new PLike(target, like.Kind, s, true)));
                }

            case HasExpr has:
                {
                    var target = Value(has.Target, n);
                    var flags = new VLiteral(has.Flags);
                    var masked = new VArith(ArithOp.BitAnd, target, flags, target.Kind, target.Nullable);
                    var guard = NotNull(target);
                    return (And(guard, new PCompare(masked, CmpOp.Eq, flags)), And(guard, new PCompare(masked, CmpOp.Ne, flags)));
                }

            case IsTrueExpr isTrue:
                {
                    var value = Value(isTrue.Value, n);
                    var guard = NotNull(value);
                    return (And(guard, new PCompare(value, CmpOp.Eq, new VLiteral(new LiteralExpr(SqlValue.Of(true))))),
                            And(guard, new PCompare(value, CmpOp.Eq, new VLiteral(new LiteralExpr(SqlValue.Of(false))))));
                }

            case InExpr i:
                return In(i, n);
            case AnyAllExpr a:
                {
                    if (!a.IsAll)
                    {
                        var where = a.Predicate is null ? _true : Lower(a.Predicate, n).T;
                        return (new PExists(a, where, false), new PExists(a, where, true));
                    }

                    var violates = Not(Lower(a.Predicate!, n).T);   // a child for which the predicate isn't true
                    return (new PExists(a, violates, true), new PExists(a, violates, false));
                }

            default:
                throw new InvalidOperationException("Not a boolean expression: " + e.GetType().Name);
        }
    }

    private static (Pred T, Pred F) Compare(CompareExpr c, Nullability n)
    {
        bool nullL = c.Left is LiteralExpr { IsNull: true }, nullR = c.Right is LiteralExpr { IsNull: true };
        if (c.Op is CmpOp.Eq or CmpOp.Ne)
        {
            Pred t, f;
            if (nullL && nullR)
            {
                t = _true;
                f = _false;
            }
            else if (nullL || nullR)
            {
                var v = Value(nullL ? c.Right : c.Left, n);
                t = IsNull(v);
                f = NotNull(v);
            }
            else
            {
                VExpr l = Value(c.Left, n), r = Value(c.Right, n);
                var eq = new PCompare(l, CmpOp.Eq, r);
                var ne = new PCompare(l, CmpOp.Ne, r);
                if (l.Nullable && r.Nullable)
                {
                    t = Or(And(NotNull(l), NotNull(r), eq), And(IsNull(l), IsNull(r)));
                    f = Not(t);
                }
                else
                {
                    t = And(NotNull(l), NotNull(r), eq);
                    f = Or(IsNull(l), IsNull(r), ne);
                }
            }

            return c.Op == CmpOp.Eq ? (t, f) : (f, t);
        }

        // gt/lt with a null operand are false. ge/le (OData 4.0 errata03 Part 2 §5.1.1.1.4, §5.1.1.1.6): "If only one
        // operand is null, the operator returns false. If both operands are null, it returns true because null is equal
        // to itself."
        var orEqual = c.Op is CmpOp.Ge or CmpOp.Le;
        if (nullL || nullR)
        {
            if (!orEqual)
            {
                return (_false, _true);
            }

            if (nullL && nullR)
            {
                return (_true, _false);
            }

            var v = Value(nullL ? c.Right : c.Left, n);
            return (IsNull(v), NotNull(v));
        }

        VExpr left = Value(c.Left, n), right = Value(c.Right, n);
        var compare = new PCompare(left, c.Op, right);
        if (orEqual && left.Nullable && right.Nullable)
        {
            var t = Or(And(NotNull(left), NotNull(right), compare), And(IsNull(left), IsNull(right)));
            return (t, Not(t));
        }

        return (And(NotNull(left), NotNull(right), compare),
                Or(IsNull(left), IsNull(right), new PCompare(left, Inverse(c.Op), right)));
    }

    private static (Pred T, Pred F) In(InExpr i, Nullability n)
    {
        var target = Value(i.Target, n);
        var items = i.Items.Where(x => !x.IsNull).Select(x => new VLiteral(x)).ToArray();
        var hasNull = items.Length != i.Items.Length;
        var inList = items.Length == 0 ? _false : And(NotNull(target), new PIn(target, items, false));
        var notInList = items.Length == 0 ? _true : Or(IsNull(target), new PIn(target, items, true));
        if (!hasNull)
        {
            return (inList, notInList);
        }

        return (Or(inList, IsNull(target)), And(NotNull(target), notInList));
    }

    internal static VExpr Value(Expr e, Nullability n)
    {
        switch (e)
        {
            case MemberExpr m:
                return new VMember(m.Scope, m.Member, n(m.Scope, m.Member));
            case LiteralExpr { IsNull: false } l:
                return new VLiteral(l);
            case FuncExpr f:
                {
                    var args = f.Arguments.Select(a => Value(a, n)).ToArray();
                    return new VFunc(f.Function, args, f.Type.Kind, args.Any(a => a.Nullable));
                }

            case ArithExpr a:
                {
                    var left = Value(a.Left, n);
                    var right = a.Right is null ? null : Value(a.Right, n);
                    return new VArith(a.Op, left, right, a.Type.Kind, left.Nullable || right?.Nullable == true);
                }

            default:
                throw new InvalidOperationException("Not a value: " + e.GetType().Name);
        }
    }

    private static CmpOp Inverse(CmpOp op) => op switch
    {
        CmpOp.Gt => CmpOp.Le,
        CmpOp.Ge => CmpOp.Lt,
        CmpOp.Lt => CmpOp.Ge,
        CmpOp.Le => CmpOp.Gt,
        CmpOp.Eq => CmpOp.Ne,
        _ => CmpOp.Eq,
    };

    private static Pred IsNull(VExpr v) => v.Nullable ? new PIsNull(v, false) : _false;

    private static Pred NotNull(VExpr v) => v.Nullable ? new PIsNull(v, true) : _true;

    private static Pred Not(Pred p) => p switch
    {
        PConst c => c.Value ? _false : _true,
        PNot n => n.Inner,
        PIsNull n => new PIsNull(n.Operand, !n.Negated),
        PExists x => new PExists(x.Source, x.Where, !x.Negated),
        _ => new PNot(p),
    };

    private static Pred And(params Pred[] items)
    {
        var list = new List<Pred>();
        foreach (var p in items)
        {
            if (p is PConst c)
            {
                if (!c.Value)
                {
                    return _false;
                }

                continue;
            }

            if (p is PAnd a)
            {
                list.AddRange(a.Items);
            }
            else
            {
                list.Add(p);
            }
        }

        return list.Count switch { 0 => _true, 1 => list[0], _ => new PAnd([.. list]) };
    }

    private static Pred Or(params Pred[] items)
    {
        var list = new List<Pred>();
        foreach (var p in items)
        {
            if (p is PConst c)
            {
                if (c.Value)
                {
                    return _true;
                }

                continue;
            }

            if (p is POr o)
            {
                list.AddRange(o.Items);
            }
            else
            {
                list.Add(p);
            }
        }

        return list.Count switch { 0 => _false, 1 => list[0], _ => new POr([.. list]) };
    }
}
