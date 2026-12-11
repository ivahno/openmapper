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
    private static readonly VLiteral _litTrue = new(new LiteralExpr(SqlValue.Of(true)));
    private static readonly VLiteral _litFalse = new(new LiteralExpr(SqlValue.Of(false)));

    /// <summary>The predicate for $filter: rows where the expression is true (false and null are omitted).</summary>
    public static Pred WhenTrue(Expr e, Nullability nullability) => Lower(e, nullability, negated: false);

    private static Pred Lower(Expr e, Nullability n, bool negated)
    {
        switch (e)
        {
            case BoolLiteral b:
                return (b.Value ^ negated) ? _true : _false;
            case NullBoolLiteral:
                return _false;
            case LogicalExpr l:
                return (l.IsOr ^ negated)
                    ? Or(Lower(l.Left, n, negated), Lower(l.Right, n, negated))
                    : And(Lower(l.Left, n, negated), Lower(l.Right, n, negated));

            case NotExpr not:
                return Lower(not.Inner, n, !negated);

            case CompareExpr c:
                return Compare(c, n, negated);
            case LikeExpr like:
                {
                    if (like.Pattern.IsNull)
                    {
                        return _false;   // contains(x, null) is null
                    }

                    var target = Value(like.Target, n);
                    return And(NotNull(target), new PLike(target, like.Kind, like.Pattern.Value!.Value.Str!, negated));
                }

            case HasExpr has:
                {
                    var target = Value(has.Target, n);
                    var flags = new VLiteral(has.Flags);
                    var masked = new VArith(ArithOp.BitAnd, target, flags, target.Kind, target.Nullable);
                    return And(NotNull(target), new PCompare(masked, negated ? CmpOp.Ne : CmpOp.Eq, flags));
                }

            case IsTrueExpr isTrue:
                {
                    var value = Value(isTrue.Value, n);
                    return And(NotNull(value), new PCompare(value, CmpOp.Eq, negated ? _litFalse : _litTrue));
                }

            case InExpr i:
                return In(i, n, negated);
            case AnyAllExpr a:
                {
                    if (!a.IsAll)
                    {
                        var where = a.Predicate is null ? _true : Lower(a.Predicate, n, negated: false);
                        return new PExists(a, where, negated);
                    }

                    var violates = Not(Lower(a.Predicate!, n, negated: false));   // a child for which the predicate isn't true
                    return new PExists(a, violates, !negated);
                }

            default:
                throw new InvalidOperationException("Not a boolean expression: " + e.GetType().Name);
        }
    }

    private static Pred Compare(CompareExpr c, Nullability n, bool negated)
    {
        bool nullL = c.Left is LiteralExpr { IsNull: true }, nullR = c.Right is LiteralExpr { IsNull: true };
        if (c.Op is CmpOp.Eq or CmpOp.Ne)
        {
            var isNe = (c.Op == CmpOp.Ne) ^ negated;
            if (nullL && nullR)
            {
                return isNe ? _false : _true;
            }

            if (nullL || nullR)
            {
                var v = Value(nullL ? c.Right : c.Left, n);
                return isNe ? NotNull(v) : IsNull(v);
            }

            VExpr l = Value(c.Left, n), r = Value(c.Right, n);
            if (l.Nullable && r.Nullable)
            {
                var t = Or(And(NotNull(l), NotNull(r), new PCompare(l, CmpOp.Eq, r)), And(IsNull(l), IsNull(r)));
                return isNe ? Not(t) : t;
            }

            return isNe
                ? Or(IsNull(l), IsNull(r), new PCompare(l, CmpOp.Ne, r))
                : And(NotNull(l), NotNull(r), new PCompare(l, CmpOp.Eq, r));
        }

        // gt/lt with a null operand are false. ge/le (OData 4.0 errata03 Part 2 §5.1.1.1.4, §5.1.1.1.6): "If only one
        // operand is null, the operator returns false. If both operands are null, it returns true because null is equal
        // to itself."
        var orEqual = c.Op is CmpOp.Ge or CmpOp.Le;
        if (nullL || nullR)
        {
            if (!orEqual)
            {
                return negated ? _true : _false;
            }

            if (nullL && nullR)
            {
                return negated ? _false : _true;
            }

            var v = Value(nullL ? c.Right : c.Left, n);
            return negated ? NotNull(v) : IsNull(v);
        }

        VExpr left = Value(c.Left, n), right = Value(c.Right, n);
        if (orEqual && left.Nullable && right.Nullable)
        {
            var t = Or(And(NotNull(left), NotNull(right), new PCompare(left, c.Op, right)), And(IsNull(left), IsNull(right)));
            return negated ? Not(t) : t;
        }

        return negated
            ? Or(IsNull(left), IsNull(right), new PCompare(left, Inverse(c.Op), right))
            : And(NotNull(left), NotNull(right), new PCompare(left, c.Op, right));
    }

    private static Pred In(InExpr i, Nullability n, bool negated)
    {
        var target = Value(i.Target, n);
        var count = 0;
        for (var k = 0; k < i.Items.Length; k++)
        {
            if (!i.Items[k].IsNull)
            {
                count++;
            }
        }

        var hasNull = count != i.Items.Length;
        VLiteral[] items;
        if (count == 0)
        {
            items = [];
        }
        else
        {
            items = new VLiteral[count];
            var pos = 0;
            for (var k = 0; k < i.Items.Length; k++)
            {
                if (!i.Items[k].IsNull)
                {
                    items[pos++] = new VLiteral(i.Items[k]);
                }
            }
        }

        if (!negated)
        {
            var inList = items.Length == 0 ? _false : And(NotNull(target), new PIn(target, items, false));
            return hasNull ? Or(inList, IsNull(target)) : inList;
        }

        var notInList = items.Length == 0 ? _true : Or(IsNull(target), new PIn(target, items, true));
        return hasNull ? And(NotNull(target), notInList) : notInList;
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
                    var args = f.Arguments.Length == 0 ? Array.Empty<VExpr>() : new VExpr[f.Arguments.Length];
                    var nullable = false;
                    for (var k = 0; k < args.Length; k++)
                    {
                        var arg = Value(f.Arguments[k], n);
                        args[k] = arg;
                        if (arg.Nullable)
                        {
                            nullable = true;
                        }
                    }

                    return new VFunc(f.Function, args, f.Type.Kind, nullable);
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

    private static Pred And(Pred a, Pred b)
    {
        if (a is PConst ca)
        {
            return ca.Value ? b : _false;
        }

        if (b is PConst cb)
        {
            return cb.Value ? a : _false;
        }

        if (a is PAnd aa)
        {
            if (b is PAnd bb)
            {
                var merged = new Pred[aa.Items.Length + bb.Items.Length];
                aa.Items.CopyTo(merged, 0);
                bb.Items.CopyTo(merged, aa.Items.Length);
                return new PAnd(merged);
            }

            var appended = new Pred[aa.Items.Length + 1];
            aa.Items.CopyTo(appended, 0);
            appended[aa.Items.Length] = b;
            return new PAnd(appended);
        }

        if (b is PAnd bAnd)
        {
            var prepended = new Pred[bAnd.Items.Length + 1];
            prepended[0] = a;
            bAnd.Items.CopyTo(prepended, 1);
            return new PAnd(prepended);
        }

        return new PAnd([a, b]);
    }

    private static Pred And(Pred a, Pred b, Pred c) => And(And(a, b), c);

    private static Pred Or(Pred a, Pred b)
    {
        if (a is PConst ca)
        {
            return ca.Value ? _true : b;
        }

        if (b is PConst cb)
        {
            return cb.Value ? _true : a;
        }

        if (a is POr aa)
        {
            if (b is POr bb)
            {
                var merged = new Pred[aa.Items.Length + bb.Items.Length];
                aa.Items.CopyTo(merged, 0);
                bb.Items.CopyTo(merged, aa.Items.Length);
                return new POr(merged);
            }

            var appended = new Pred[aa.Items.Length + 1];
            aa.Items.CopyTo(appended, 0);
            appended[aa.Items.Length] = b;
            return new POr(appended);
        }

        if (b is POr bOr)
        {
            var prepended = new Pred[bOr.Items.Length + 1];
            prepended[0] = a;
            bOr.Items.CopyTo(prepended, 1);
            return new POr(prepended);
        }

        return new POr([a, b]);
    }

    private static Pred Or(Pred a, Pred b, Pred c) => Or(Or(a, b), c);
}
